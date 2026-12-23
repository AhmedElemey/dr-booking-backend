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
    /// Queues the write for one appointment. Nothing is queued when the doctor has no live connection: there is no
    /// calendar to write to, and the doctor's page is where he learns that.
    /// </summary>
    public async Task EnqueueAsync(Guid clinicId, Guid doctorId, Guid appointmentId, DoctorCalendarEventKind kind, CancellationToken ct)
    {
        var connection = await db.DoctorCalendarConnections
            .FirstOrDefaultAsync(c => c.ClinicId == clinicId && c.DoctorId == doctorId, ct);
        if (connection is null || !connection.SyncEnabled)
        {
            return;
        }

        // A row that has not gone out yet is reused, so a booking moved twice in a minute is one write, not three.
        var row = await db.DoctorCalendarOutbox
            .FirstOrDefaultAsync(r => r.AppointmentId == appointmentId && r.SentAt == null, ct);
        var now = Now;
        if (row is null)
        {
            row = new DoctorCalendarOutbox
            {
                ClinicId = clinicId,
                DoctorId = doctorId,
                AppointmentId = appointmentId,
                CreatedAt = now,
                NextAttemptAt = now,
            };
            db.DoctorCalendarOutbox.Add(row);
        }

        row.Kind = kind;
        row.Attempts = 0;
        row.NextAttemptAt = now;
        row.LastError = null;
    }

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
            db.DoctorCalendarOutbox.Remove(row);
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
            // The visit is gone; a delete has nothing to delete either.
            db.DoctorCalendarOutbox.Remove(row);
            return true;
        }

        try
        {
            if (connection.CalendarId.Length == 0)
            {
                var name = await CalendarNameAsync(connection.ClinicId, ct);
                connection.CalendarId = await google.EnsureCalendarAsync(refresh, name, ct);
            }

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

            row.SentAt = Now;
            row.LastError = null;
            connection.LastSyncedAt = row.SentAt;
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
        var zone = ClinicTime.FindZone(clinic.Timezone);
        var startLocal = ClinicTime.ToLocal(appointment.Slot!.StartsAt, zone);
        var endLocal = ClinicTime.ToLocal(appointment.Slot.EndsAt, zone);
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
