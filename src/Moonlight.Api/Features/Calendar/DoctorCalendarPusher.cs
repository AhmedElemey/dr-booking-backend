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

        // The queue holds every clinic's rows and this is not a request: nothing here belongs to one clinic's scope.
        scope.ServiceProvider.GetRequiredService<ClinicScope>().CrossClinic();
        var db = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<DoctorCalendarQueue>();

        // The switch is a clinic's, not the deployment's: one clinic can be on from the console while the platform
        // default is off, and another can be off while the default is on. So the clinics that are due are filtered
        // before the claim, not after it, or a switched-off clinic's rows would fill every batch and be leased forever.
        var features = scope.ServiceProvider.GetRequiredService<FeatureService>();
        var dueClinics = await db.DoctorCalendarOutbox.AsNoTracking()
            .Where(r => r.SentAt == null && r.NextAttemptAt <= clock.GetUtcNow().UtcDateTime)
            .Select(r => r.ClinicId)
            .Distinct()
            .ToListAsync(ct);
        var sending = dueClinics.Where(clinicId => features.IsEnabled(FeatureKeys.DoctorCalendarSync, clinicId)).ToList();
        if (sending.Count == 0)
        {
            return 0;
        }

        // The claim leases the rows and commits before a single Google call, so a booking or a cancellation of a visit
        // in this batch never waits behind Google: it only has to wait for a short UPDATE.
        var rows = await ClaimAsync(db, options.Value.PushBatchSize, sending, ct);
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

        return done;
    }

    /// <summary>
    /// Takes the due rows of the clinics that may send, and leases them: each one's next attempt moves a whole lease into the future, in one
    /// short statement that takes the row locks with <c>FOR UPDATE SKIP LOCKED</c> and releases them immediately. A second
    /// instance steps over a leased row instead of sending it again, and a row whose push dies with the process comes
    /// back on its own when the lease runs out.
    /// </summary>
    public async Task<List<DoctorCalendarOutbox>> ClaimAsync(MoonlightDbContext db, int batch, IReadOnlyList<Guid> clinics, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var take = Math.Clamp(batch, 1, 200);
        var ids = new List<Guid>();

        await db.Database.OpenConnectionAsync(ct);
        await using (var command = db.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = """
                UPDATE doctor_calendar_outbox
                SET next_attempt_at = @lease
                WHERE id IN (
                    SELECT id FROM doctor_calendar_outbox
                    WHERE sent_at IS NULL AND next_attempt_at <= @now AND clinic_id = ANY(@clinics)
                    ORDER BY next_attempt_at
                    LIMIT @take
                    FOR UPDATE SKIP LOCKED)
                RETURNING id
                """;
            var lease = command.CreateParameter();
            lease.ParameterName = "lease";
            lease.Value = now.AddSeconds(Math.Clamp(options.Value.PushLeaseSeconds, 30, 3600));
            command.Parameters.Add(lease);
            var at = command.CreateParameter();
            at.ParameterName = "now";
            at.Value = now;
            command.Parameters.Add(at);
            var limit = command.CreateParameter();
            limit.ParameterName = "take";
            limit.Value = take;
            command.Parameters.Add(limit);
            var clinicFilter = command.CreateParameter();
            clinicFilter.ParameterName = "clinics";
            clinicFilter.Value = clinics.ToArray();
            command.Parameters.Add(clinicFilter);

            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        if (ids.Count == 0)
        {
            return [];
        }

        return await db.DoctorCalendarOutbox.Where(r => ids.Contains(r.Id)).ToListAsync(ct);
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
