namespace Moonlight.Api.Domain;

/// <summary>
/// A stretch of days one doctor is away from his clinic. The row is the clinic's own record of it: the dates in the
/// clinic's timezone, an optional reason that stays inside the clinic, who put it there, and who called it off. A leave
/// is never deleted: cancelling fills the cancellation columns and the row stays in the history with its note.
/// While a leave is active no slot of that doctor is bookable on its days, and the bookings already made there are the
/// clinic's to cancel or move through the ordinary appointment routes.
/// </summary>
public class DoctorLeave
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid DoctorId { get; set; }

    /// <summary>First day away, as a clinic-local date.</summary>
    public DateOnly FromDate { get; set; }

    /// <summary>Last day away, inclusive.</summary>
    public DateOnly ToDate { get; set; }

    /// <summary>Why the doctor is away. Optional, at most 300 characters, and never shown to a patient.</summary>
    public string? Reason { get; set; }

    /// <summary>The admin who entered it, or the doctor himself.</summary>
    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public Guid? CancelledByUserId { get; set; }

    public DateTime? CancelledAt { get; set; }

    /// <summary>Why the leave was called off. Optional, at most 300 characters.</summary>
    public string? CancelNote { get; set; }
}
