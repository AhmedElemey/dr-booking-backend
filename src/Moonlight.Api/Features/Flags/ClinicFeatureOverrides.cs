using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Flags;

/// <summary>
/// In-memory copy of the platform admin's per-clinic feature overrides (table clinic_feature_overrides).
/// Loaded at startup (a failed first load stops the host) and refreshed in the background by <see cref="ClinicFeatureOverridesRefresher"/>; the admin API
/// also keeps it current on every write. Reading it never touches the database, takes no lock and blocks no thread.
/// </summary>
public sealed class ClinicFeatureOverrides(IServiceScopeFactory scopes)
{
    private sealed record State(
        IReadOnlyDictionary<Guid, Dictionary<string, bool>> Overrides,
        IReadOnlySet<Guid> DentalClinics,
        Guid? SoleClinicId,
        bool Loaded);

    private static readonly State Empty = new(new Dictionary<Guid, Dictionary<string, bool>>(), new HashSet<Guid>(), null, false);

    private readonly object _write = new();
    private volatile State _state = Empty;
    private long _localWrites;

    /// <summary>True once the database was read successfully at least once.</summary>
    public bool IsLoaded => _state.Loaded;

    /// <summary>The override for (clinic, key), or null when the super admin never set one.</summary>
    public bool? Get(Guid clinicId, string key) =>
        // An old override of a platform key (saved before the key became platform-wide) is ignored, never applied.
        FeatureKeys.Platform.Contains(key) ? null :
        _state.Overrides.TryGetValue(clinicId, out var map) && map.TryGetValue(key, out var on) ? on : null;

    /// <summary>True when the super admin set at least one switch for this clinic.</summary>
    public bool HasAny(Guid clinicId) => _state.Overrides.TryGetValue(clinicId, out var map) && map.Count > 0;

    /// <summary>The id of the only clinic in the deployment, or null when there are none or several (refreshed every minute).</summary>
    public Guid? SoleClinicId => _state.SoleClinicId;

    /// <summary>
    /// True when the clinic has a doctor in one of the dental specialties, which is what makes it a dental clinic and what
    /// the dental chart follows by default (Ahmed, Dec 19, 2026). Refreshed with the overrides.
    /// </summary>
    public bool IsDentalClinic(Guid clinicId) => _state.DentalClinics.Contains(clinicId);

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
            // The overrides of every clinic, on purpose: this copy is what the platform admin and the jobs read.
            scope.ServiceProvider.GetRequiredService<ClinicScope>().CrossClinic();
            var db = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
            var rows = await db.ClinicFeatureOverrides.AsNoTracking().ToListAsync(ct);
            var clinicIds = await db.Clinics.AsNoTracking().Select(c => c.Id).Take(2).ToListAsync(ct);
            var dentalIds = await db.Doctors.AsNoTracking()
                .Where(d => ReferenceData.DentalSpecialtyIds.Contains(d.SpecialtyId))
                .Select(d => d.ClinicId)
                .Distinct()
                .ToListAsync(ct);
            var overrides = rows
                .GroupBy(r => r.ClinicId)
                .ToDictionary(g => g.Key, g => g.ToDictionary(r => r.Key, r => r.Enabled));

            lock (_write)
            {
                if (Volatile.Read(ref _localWrites) != before && attempt < 2)
                {
                    continue;
                }

                _state = new State(overrides, dentalIds.ToHashSet(), clinicIds.Count == 1 ? clinicIds[0] : null, true);
                return;
            }
        }
    }
}

/// <summary>
/// Loads <see cref="ClinicFeatureOverrides"/> when the host starts and refreshes it every minute, so a booking request never
/// loads it itself. The first load is tried five times, five seconds apart (a serverless database can need a few seconds to
/// wake); if all fail the host does not start (the platform restarts the service), so a clinic never runs on wrong settings. A refresh that fails after a successful load is logged and the last good copy keeps serving.
/// </summary>
public sealed class ClinicFeatureOverridesRefresher(
    ClinicFeatureOverrides overrides,
    ILogger<ClinicFeatureOverridesRefresher> logger,
    TimeSpan? startRetryDelay = null) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    internal const int StartAttempts = 5;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        var delay = startRetryDelay ?? TimeSpan.FromSeconds(5);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await overrides.RefreshAsync(cancellationToken);
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < StartAttempts)
            {
                logger.LogWarning(ex, "Loading the clinic feature overrides failed (attempt {Attempt} of {Attempts}); trying again in {Delay}.", attempt, StartAttempts, delay);
                await Task.Delay(delay, cancellationToken);
            }
        }

        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(Interval, stoppingToken);
                await RefreshQuietlyAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Host is stopping.
        }
    }

    /// <summary>One background refresh. A failure is logged, never thrown: the previous copy stays in use.</summary>
    public async Task RefreshQuietlyAsync(CancellationToken ct)
    {
        try
        {
            await overrides.RefreshAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Refreshing the clinic feature overrides failed; the last good copy stays in use.");
        }
    }
}
