using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Calendar;

/// <summary>
/// Sends the calendar writes a booking queued: it ticks on its own timer, claims the rows that are due with
/// <c>FOR UPDATE SKIP LOCKED</c>, and pushes each one through the queue. Two instances of the API can run at the same
/// time without either sending the same row, because the claim holds a row lock until the batch is committed. A row that
/// fails keeps its attempt and its backoff and never stops the rows behind it. Nothing happens at all when the switch is
/// off or the deployment has no Google client.
/// </summary>
public sealed class DoctorCalendarPusher(
    IServiceScopeFactory scopes,
    IOptions<CalendarOptions> options,
    TimeProvider clock,
    ILogger<DoctorCalendarPusher> logger) : BackgroundService
{
    // The first tick waits a whole interval: a deploy does not open a burst of Google calls, and a test host that lives
    // for seconds never runs the loop at all.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(options.Value.PushIntervalSeconds, 5, 3600));
        using var timer = new PeriodicTimer(interval, clock);
        while (await WaitAsync(timer, stoppingToken))
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The calendar push run failed; the next tick tries again.");
            }
        }
    }

    /// <summary>One run: claim the rows that are due, push them, and answer how many are done with.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (!Configured())
        {
            return 0;
        }

        using var scope = scopes.CreateScope();
        if (!scope.ServiceProvider.GetRequiredService<FeatureService>().IsEnabled(FeatureKeys.DoctorCalendarSync))
        {
            return 0;
        }

        // The queue holds every clinic's rows and this is not a request: nothing here belongs to one clinic's scope.
        scope.ServiceProvider.GetRequiredService<ClinicScope>().CrossClinic();
        var db = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<DoctorCalendarQueue>();

        // The claim and the sends share one transaction. The row locks the claim takes are what stop a second instance
        // sending the same row, and they are released together when the batch is committed.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await ClaimAsync(db, options.Value.PushBatchSize, ct);
        var done = 0;
        foreach (var row in rows)
        {
            try
            {
                if (await queue.PushAsync(row, ct))
                {
                    done++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One row never blocks the batch: it keeps whatever the queue recorded and the next run tries it again.
                logger.LogError(ex, "The calendar write for appointment {AppointmentId} could not be pushed.", row.AppointmentId);
            }
        }

        await tx.CommitAsync(ct);
        return done;
    }

    /// <summary>
    /// The rows that are due, locked for the caller's transaction so a second pusher steps over them instead of waiting
    /// or taking them too. Oldest first, so a row that has waited longest goes first.
    /// </summary>
    public Task<List<DoctorCalendarOutbox>> ClaimAsync(MoonlightDbContext db, int batch, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var take = Math.Clamp(batch, 1, 200);
        return db.DoctorCalendarOutbox
            .FromSql($"""
                SELECT * FROM doctor_calendar_outbox
                WHERE sent_at IS NULL AND next_attempt_at <= {now}
                ORDER BY next_attempt_at
                LIMIT {take}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);
    }

    // A push needs the client and its secret. The redirect address is only for connecting, which is why IsConfigured is
    // not the test here: a deployment that connected doctors already has everything a push needs.
    private bool Configured() =>
        !string.IsNullOrWhiteSpace(options.Value.ClientId) && !string.IsNullOrWhiteSpace(options.Value.ClientSecret);

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
