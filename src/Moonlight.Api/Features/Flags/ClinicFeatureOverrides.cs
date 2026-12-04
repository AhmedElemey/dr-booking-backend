using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Flags;

/// <summary>
/// In-memory copy of the platform admin's per-clinic feature overrides (table clinic_feature_overrides).
/// Loaded once at startup and refreshed in the background by <see cref="ClinicFeatureOverridesRefresher"/>; the admin API
/// also keeps it current on every write. Reading it never touches the database, takes no lock and blocks no thread.
/// </summary>
public sealed class ClinicFeatureOverrides(IServiceScopeFactory scopes)
{
    private sealed record State(IReadOnlyDictionary<Guid, Dictionary<string, bool>> Overrides, Guid? SoleClinicId, bool Loaded);

    private static readonly State Empty = new(new Dictionary<Guid, Dictionary<string, bool>>(), null, false);

    private readonly object _write = new();
    private volatile State _state = Empty;
    private long _localWrites;

    /// <summary>True once the database was read successfully at least once.</summary>
    public bool IsLoaded => _state.Loaded;

    /// <summary>The override for (clinic, key), or null when the super admin never set one.</summary>
    public bool? Get(Guid clinicId, string key) =>
        _state.Overrides.TryGetValue(clinicId, out var map) && map.TryGetValue(key, out var on) ? on : null;

    /// <summary>The id of the only clinic in the deployment, or null when there are none or several (refreshed every minute).</summary>
    public Guid? SoleClinicId => _state.SoleClinicId;

    /// <summary>Replaces the cached overrides of one clinic after the admin API persisted them.</summary>
    public void SetLocal(Guid clinicId, IReadOnlyDictionary<string, bool> map)
    {
        lock (_write)
        {
            var copy = new Dictionary<Guid, Dictionary<string, bool>>(_state.Overrides) { [clinicId] = new Dictionary<string, bool>(map) };
            _state = _state with { Overrides = copy };
            _localWrites++;
        }
    }

    /// <summary>Reads both tables with async queries in a scope of its own and swaps the copy in one step.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        // A SetLocal that lands while the read is in flight is newer than the read: read again rather than overwrite it.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = Volatile.Read(ref _localWrites);
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
            var rows = await db.ClinicFeatureOverrides.AsNoTracking().ToListAsync(ct);
            var clinicIds = await db.Clinics.AsNoTracking().Select(c => c.Id).Take(2).ToListAsync(ct);
            var overrides = rows
                .GroupBy(r => r.ClinicId)
                .ToDictionary(g => g.Key, g => g.ToDictionary(r => r.Key, r => r.Enabled));

            lock (_write)
            {
                if (Volatile.Read(ref _localWrites) != before && attempt < 2)
                {
                    continue;
                }

                _state = new State(overrides, clinicIds.Count == 1 ? clinicIds[0] : null, true);
                return;
            }
        }
    }
}

/// <summary>
/// Loads <see cref="ClinicFeatureOverrides"/> when the host starts and refreshes it every minute, so a booking request never
/// loads it itself. A failed load is logged and retried shortly; until one succeeds the deployment-wide switches apply.
/// </summary>
public sealed class ClinicFeatureOverridesRefresher(ClinicFeatureOverrides overrides, ILogger<ClinicFeatureOverridesRefresher> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await TryRefreshAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(overrides.IsLoaded ? Interval : RetryInterval, stoppingToken);
                await TryRefreshAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Host is stopping.
        }
    }

    private async Task TryRefreshAsync(CancellationToken ct)
    {
        try
        {
            await overrides.RefreshAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Loading the clinic feature overrides failed; the previous copy stays in use and the load is retried.");
        }
    }
}
