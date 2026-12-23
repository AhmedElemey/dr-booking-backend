using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Calendar;

/// <summary>
/// The daily check that repairs what the sync missed. For each connected doctor it reads his Dr-booking calendar once,
/// compares it with his visits of the last days and the next weeks, and queues a write for every visit whose event is
/// missing or wrong and a delete for every cancelled visit whose event is still there.
/// It never writes to Google itself: what it finds goes through the same outbox the bookings use, and the pusher sends
/// it. It only ever acts on event ids our own outbox recorded, so an event the doctor added himself is left alone.
/// </summary>
public sealed class DoctorCalendarReconciler(
    IServiceScopeFactory scopes,
    IOptions<CalendarOptions> options,
    TimeProvider clock,
    ILogger<DoctorCalendarReconciler> logger) : BackgroundService
{
    // Our events are searched for further back than the visits are, so an event left at a visit's old time is still
    // recognised as that visit's event instead of being written a second time.
    private const int EventMarginDays = 60;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(Math.Clamp(options.Value.ReconcileFirstDelayMinutes, 1, 1440)), clock, stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromHours(Math.Clamp(options.Value.ReconcileIntervalHours, 1, 168)), clock);
            do
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The daily calendar check failed; the next one tries again.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }

    /// <summary>One check of every connected doctor. Answers how many writes it queued.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.Value.ClientId) || string.IsNullOrWhiteSpace(options.Value.ClientSecret))
        {
            return 0;
        }

        List<Guid> connections;
        using (var scope = scopes.CreateScope())
        {
            var features = scope.ServiceProvider.GetRequiredService<FeatureService>();
            var rows = await CrossClinicDb(scope).DoctorCalendarConnections.AsNoTracking()
                .Where(c => c.SyncEnabled)
                .OrderBy(c => c.Id)
                .Select(c => new { c.Id, c.ClinicId })
                .ToListAsync(ct);

            // The switch is each clinic's own, so it is read per connection and not once for the whole run.
            connections = rows.Where(c => features.IsEnabled(FeatureKeys.DoctorCalendarSync, c.ClinicId)).Select(c => c.Id).ToList();
        }

        var queued = 0;
        foreach (var id in connections)
        {
            try
            {
                // A context per doctor: what fails for one leaves nothing behind for the next one's save.
                using var scope = scopes.CreateScope();
                queued += await ReconcileAsync(scope, id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The daily calendar check of connection {ConnectionId} failed; tomorrow's tries again.", id);
            }
        }

        if (queued > 0)
        {
            logger.LogInformation("The daily calendar check queued {Count} repairs.", queued);
        }

        return queued;
    }

    private async Task<int> ReconcileAsync(IServiceScope scope, Guid connectionId, CancellationToken ct)
    {
        var db = CrossClinicDb(scope);
        var connection = await db.DoctorCalendarConnections.FirstOrDefaultAsync(c => c.Id == connectionId && c.SyncEnabled, ct);
        if (connection is null
            || !scope.ServiceProvider.GetRequiredService<CalendarSecretProtector>().TryUnprotect(connection.EncryptedRefreshToken, out var refresh))
        {
            // An unreadable token is the pusher's to report: it marks the connection broken on the next write.
            return 0;
        }

        var readAt = clock.GetUtcNow().UtcDateTime;
        var from = readAt.AddDays(-Math.Clamp(options.Value.ReconcilePastDays, 0, 90));
        var to = readAt.AddDays(Math.Clamp(options.Value.ReconcileFutureDays, 1, 365));

        // Google is read before the transaction, so nothing is locked while it answers.
        var calendarId = connection.CalendarId;
        IReadOnlyList<GoogleCalendarEvent>? listed = [];
        if (calendarId.Length > 0)
        {
            try
            {
                listed = await scope.ServiceProvider.GetRequiredService<IGoogleCalendarClient>()
                    .ListEventsAsync(refresh, calendarId, new DateTimeOffset(from.AddDays(-EventMarginDays), TimeSpan.Zero), ct);
            }
            catch (GoogleRevokedException)
            {
                connection.SyncEnabled = false;
                connection.LastError = "Google refused the connection. Connect the calendar again.";
                connection.UpdatedAt = readAt;
                await db.SaveChangesAsync(ct);
                return 0;
            }
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // One check at a time per doctor, even with two instances of the API: the second one finds the first one's rows.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM doctor_calendar_connections WHERE id = {connectionId} FOR UPDATE", ct);
        await db.Entry(connection).ReloadAsync(ct);
        if (db.Entry(connection).State == EntityState.Detached || !connection.SyncEnabled || connection.CalendarId != calendarId)
        {
            // Disconnected, or connected to another calendar, while Google answered: what was read is about nothing now.
            return 0;
        }

        if (listed is null)
        {
            // The doctor deleted the whole calendar. The pusher makes a new one when the id is empty.
            connection.CalendarId = "";
            connection.UpdatedAt = readAt;
            listed = [];
        }

        var events = listed.ToDictionary(e => e.Id);
        var clinic = await db.Clinics.AsNoTracking().FirstAsync(c => c.Id == connection.ClinicId, ct);
        var visits = await db.Appointments.AsNoTracking()
            .Where(a => a.ClinicId == connection.ClinicId
                && a.Slot!.DoctorId == connection.DoctorId
                && a.Slot.StartsAt >= from
                && a.Slot.StartsAt < to)
            .Select(a => new { a.Id, a.Status, Slot = a.Slot! })
            .ToListAsync(ct);
        var visitIds = visits.Select(v => v.Id).ToList();
        var written = (await db.DoctorCalendarOutbox.AsNoTracking()
                .Where(r => r.ClinicId == connection.ClinicId && r.DoctorId == connection.DoctorId && visitIds.Contains(r.AppointmentId))
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => new { r.AppointmentId, r.EventId, r.SentAt })
                .ToListAsync(ct))
            .ToLookup(r => r.AppointmentId);

        var queued = 0;
        foreach (var visit in visits)
        {
            var rows = written[visit.Id].ToList();
            if (rows.Any(r => r.SentAt is null || r.SentAt > readAt))
            {
                // A write is waiting, or went out after the calendar was read: the copy in hand is older than the truth.
                continue;
            }

            var ours = rows.Where(r => r.EventId is not null).Select(r => events.GetValueOrDefault(r.EventId!)).FirstOrDefault(e => e is not null);
            var cancelled = visit.Status == AppointmentStatus.Cancelled;
            if (cancelled ? ours is null : ours is not null && Matches(ours, DoctorCalendarQueue.DraftOf(clinic, visit.Slot)))
            {
                continue;
            }

            db.DoctorCalendarOutbox.Add(new DoctorCalendarOutbox
            {
                ClinicId = connection.ClinicId,
                DoctorId = connection.DoctorId,
                AppointmentId = visit.Id,
                Kind = cancelled ? DoctorCalendarEventKind.Delete : DoctorCalendarEventKind.Upsert,
                // Empty when the event is gone, so the pusher writes a new one instead of moving one that is not there.
                EventId = ours?.Id,
                NextAttemptAt = readAt,
                CreatedAt = readAt,
            });
            queued++;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return queued;
    }

    // The description is not compared: we send it empty, and a note the doctor added to his own event is not an error.
    private static bool Matches(GoogleCalendarEvent have, CalendarEventDraft want) =>
        have.StartsAt == want.StartsAt
        && have.EndsAt == want.EndsAt
        && (have.Summary ?? "").Trim() == want.Summary.Trim()
        && (have.Location ?? "").Trim() == want.Location.Trim();

    // Every clinic's doctors are checked and this is not a request: nothing here belongs to one clinic's scope.
    private static MoonlightDbContext CrossClinicDb(IServiceScope scope)
    {
        scope.ServiceProvider.GetRequiredService<ClinicScope>().CrossClinic();
        return scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
    }
}
