namespace Moonlight.Api.Domain;

/// <summary>Who put the block in place: the clinic admin, or the no-show rule once it exists.</summary>
public enum PatientBlockSource
{
    /// <summary>A person at the clinic decided it, and the reason says why.</summary>
    Manual,

    /// <summary>The clinic's no-show rule reached its limit and blocked the patient on its own: there is no person behind it.</summary>
    AutoNoShow,
}

/// <summary>
/// A patient the clinic does not take new bookings from. One row per (clinic, patient): blocking and unblocking flip
/// <see cref="IsActive"/> and keep the dates, and the clinic audit log keeps every round with its reason. The block follows
/// the account, so it covers the patient and everyone they book for. Nothing is deleted: past visits, the medical file and
/// the money stay exactly where they were, and the bookings already made stay until the clinic cancels them.
/// </summary>
public class PatientClinicBlock
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    /// <summary>The account, not one family member: a blocked patient cannot book for anyone on their account either.</summary>
    public Guid PatientUserId { get; set; }

    /// <summary>Why the clinic blocked the patient. Mandatory, and written to the audit log with the block.</summary>
    public required string Reason { get; set; }

    public bool IsActive { get; set; } = true;

    public PatientBlockSource Source { get; set; } = PatientBlockSource.Manual;

    /// <summary>Null for a block the no-show rule makes on its own: there is no person behind it.</summary>
    public Guid? BlockedByUserId { get; set; }

    public DateTime BlockedAt { get; set; }

    public Guid? RevokedByUserId { get; set; }

    public DateTime? RevokedAt { get; set; }

    public string? RevokeNote { get; set; }
}
