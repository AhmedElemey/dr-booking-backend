namespace Moonlight.Api.Domain;

/// <summary>What has to happen to a doctor's calendar event: write it (create or move), or remove it.</summary>
public enum DoctorCalendarEventKind
{
    /// <summary>Create the event, or move the one already there. A reschedule is the same row moved, never a second event.</summary>
    Upsert,

    /// <summary>Delete the event: the visit was cancelled.</summary>
    Delete,
}

/// <summary>
/// One calendar write waiting to go to Google. The booking path only ever writes this row, inside its own transaction:
/// Google is never called while a patient waits, so a slow or broken Google can never fail or slow a booking.
/// A hosted pusher claims the due rows, sends them, and backs off on failure; the row keeps the attempts and the reason,
/// which is what the doctor's page shows when something is wrong.
/// </summary>
public class DoctorCalendarOutbox
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid DoctorId { get; set; }

    public Guid AppointmentId { get; set; }

    public DoctorCalendarEventKind Kind { get; set; }

    /// <summary>Google's id for the event, kept after the first push so a move patches the same event.</summary>
    public string? EventId { get; set; }

    public int Attempts { get; set; }

    /// <summary>When this row may be tried again: now for a fresh row, later after a failure.</summary>
    public DateTime NextAttemptAt { get; set; }

    /// <summary>Why the last attempt failed, in words a doctor can read. Never carries a token.</summary>
    public string? LastError { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>When the write reached Google. A sent row is kept as the record of what was written.</summary>
    public DateTime? SentAt { get; set; }
}
