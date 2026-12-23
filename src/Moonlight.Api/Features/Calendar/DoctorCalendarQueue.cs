using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Calendar;

/// <summary>
/// One event as it goes to Google: the doctor's own diary, and nothing a patient wrote. The title names the clinic, the
/// location is the clinic's address, and the description is empty on purpose — no patient name, no phone, no family
/// member, no service and no note, because a calendar is shared, synced and read by whoever the doctor shares it with.
/// </summary>
public sealed record CalendarEventDraft(string Summary, string Location, string Description, DateTimeOffset StartsAt, DateTimeOffset EndsAt);

/// <summary>
/// The calendar writes a booking makes. The booking path only ever adds an outbox row, in its own transaction: Google is
/// never called while a patient waits, so a slow or broken Google cannot fail or slow a booking, and a reschedule moves
/// the event that is already there instead of adding a second one.
/// </summary>
public sealed class DoctorCalendarQueue(
    MoonlightDbContext db,
    CalendarSecretProtector protector,
    IGoogleCalendarClient google,
    TimeProvider clock,
    ILogger<DoctorCalendarQueue> logger)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Sends one queued row to Google. Answers true when there is nothing left to do with it: it was written, or there
    /// is no connection to write to any more. A failure is recorded on the row and never thrown at the booking.
    /// </summary>
    public async Task<bool> PushAsync(DoctorCalendarOutbox row, CancellationToken ct)
    {
        var connection = await db.DoctorCalendarConnections
            .FirstOrDefaultAsync(c => c.ClinicId == row.ClinicId && c.DoctorId == row.DoctorId, ct);
        if (connection is null)
        {
            // The doctor gave the connection up, or left the clinic: there is nothing to write to, and the row is done.
            // The removal is saved here, or the row comes back every time its lease runs out.
            db.DoctorCalendarOutbox.Remove(row);
            await db.SaveChangesAsync(ct);
            return true;
        }

        if (!protector.TryUnprotect(connection.EncryptedRefreshToken, out var refresh))
        {
            // The key changed under the stored token. The connection is broken and the doctor connects again.
            await BreakAsync(connection, "The calendar connection has to be made again.", ct);
            db.DoctorCalendarOutbox.Remove(row);
            await db.SaveChangesAsync(ct);
            return true;
        }

        var appointment = await db.Appointments.AsNoTracking()
            .Include(a => a.Slot)
            .FirstOrDefaultAsync(a => a.Id == row.AppointmentId, ct);
        if (appointment?.Slot is null)
        {
            // The visit is gone; a delete has nothing to delete either. Saved for the same reason as above.
            db.DoctorCalendarOutbox.Remove(row);
            await db.SaveChangesAsync(ct);
            return true;
        }

        if (row.Kind == DoctorCalendarEventKind.Upsert && appointment.Status == AppointmentStatus.Cancelled)
        {
            // Nothing is written for a cancelled visit: its event is a Delete's business. The cancellation may have turned
            // this very row into that Delete since it was claimed, so it is only dropped while it still is the write that
            // was claimed; otherwise it stays, and the next run sends the Delete.
            var claimed = row.NextAttemptAt;
            var dropped = await db.DoctorCalendarOutbox
                .Where(r => r.Id == row.Id && r.Kind == DoctorCalendarEventKind.Upsert && r.NextAttemptAt == claimed && r.SentAt == null)
                .ExecuteDeleteAsync(ct);
            db.Entry(row).State = EntityState.Detached;
            return dropped > 0;
        }

        try
        {
            if (connection.CalendarId.Length == 0)
            {
                var name = await CalendarNameAsync(connection.ClinicId, ct);
                connection.CalendarId = await google.EnsureCalendarAsync(refresh, name, ct);
            }

            var pushed = row.Kind;
            if (row.Kind == DoctorCalendarEventKind.Delete)
            {
                if (row.EventId is { Length: > 0 } doomed)
                {
                    await google.DeleteEventAsync(refresh, connection.CalendarId, doomed, ct);
                }
            }
            else
            {
                var draft = await DraftAsync(appointment, ct);
                row.EventId = row.EventId is { Length: > 0 } existing
                    ? await google.UpdateEventAsync(refresh, connection.CalendarId, existing, draft, ct)
                    : await google.CreateEventAsync(refresh, connection.CalendarId, draft, ct);
            }

            // The mark is one conditional UPDATE, not a read and then a write: the row may change while the call is out
            // (a visit in this batch can be cancelled while its write is on the wire, and the queue reuses the unsent row
            // for that). Only a row that still says what was sent is marked, and a row that changed stays due so the next
            // run sends the state that is actually there.
            // The lease is part of the test because a move keeps the kind: the queue makes a changed row due again, so a
            // row that no longer holds this run's lease was changed. The event id goes in the same statement, or the next
            // move or cancel would not know which event to touch.
            var lease = row.NextAttemptAt;
            var eventId = row.EventId;
            var marked = await db.DoctorCalendarOutbox
                .Where(r => r.Id == row.Id && r.Kind == pushed && r.NextAttemptAt == lease && r.SentAt == null)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(r => r.SentAt, (DateTime?)Now)
                        .SetProperty(r => r.EventId, eventId)
                        .SetProperty(r => r.LastError, (string?)null),
                    ct);
            if (marked == 0)
            {
                row.NextAttemptAt = Now;
                await db.SaveChangesAsync(ct);
                return false;
            }

            // The row was written by the statement above, so the tracked copy is stale and must not be saved again.
            db.Entry(row).State = EntityState.Detached;
            connection.LastSyncedAt = Now;
            connection.LastError = null;
            connection.UpdatedAt = Now;
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (GoogleRevokedException)
        {
            // Google revoked the grant (invalid_grant): the connection is broken and says so, and the row is dropped
            // rather than retried forever against a token that will never work again.
            await BreakAsync(connection, "Google refused the connection. Connect the calendar again.", ct);
            db.DoctorCalendarOutbox.Remove(row);
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex)
        {
            row.Attempts++;
            row.LastError = ex is ApiException api ? api.Detail ?? api.Code : "Google could not be reached.";
            row.NextAttemptAt = Now.AddMinutes(BackoffMinutes(row.Attempts));
            logger.LogWarning(ex, "The calendar write for appointment {AppointmentId} failed (attempt {Attempts}).", row.AppointmentId, row.Attempts);
            // The attempt count and the reason have to survive the request that failed, or the row retries forever and
            // the doctor's page never says why.
            await db.SaveChangesAsync(ct);
            return false;
        }
    }

    /// <summary>2, 4, 8 … capped at an hour: a Google outage must not turn into a request storm.</summary>
    public static int BackoffMinutes(int attempts) => Math.Min(60, (int)Math.Pow(2, Math.Clamp(attempts, 1, 6)));

    private async Task BreakAsync(DoctorCalendarConnection connection, string reason, CancellationToken ct)
    {
        connection.SyncEnabled = false;
        connection.LastError = reason;
        connection.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
    }

    private async Task<string> CalendarNameAsync(Guid clinicId, CancellationToken ct)
    {
        var name = await db.Clinics.Where(c => c.Id == clinicId).Select(c => c.NameAr).FirstOrDefaultAsync(ct);
        return $"Dr-booking - {name}";
    }

    /// <summary>The event the booking makes: the clinic's name and nothing else, the clinic's address, the visit's own
    /// time, and an empty description.</summary>
    private async Task<CalendarEventDraft> DraftAsync(Appointment appointment, CancellationToken ct)
    {
        var clinic = await db.Clinics.AsNoTracking().FirstAsync(c => c.Id == appointment.ClinicId, ct);
        return DraftOf(clinic, appointment.Slot!);
    }

    /// <summary>The event one visit should be right now. The daily check compares Google's copy against this same draft.</summary>
    public static CalendarEventDraft DraftOf(Clinic clinic, Slot slot)
    {
        var zone = ClinicTime.FindZone(clinic.Timezone);
        var startLocal = ClinicTime.ToLocal(slot.StartsAt, zone);
        var endLocal = ClinicTime.ToLocal(slot.EndsAt, zone);
        var start = new DateTimeOffset(startLocal, zone.GetUtcOffset(startLocal));
        var end = new DateTimeOffset(endLocal, zone.GetUtcOffset(endLocal));
        return new CalendarEventDraft(
            Summary: clinic.NameAr,
            Location: clinic.AddressAr,
            Description: "",
            StartsAt: start,
            EndsAt: end);
    }
}
