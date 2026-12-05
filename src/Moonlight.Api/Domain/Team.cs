namespace Moonlight.Api.Domain;

/// <summary>Whether a staff record is still with the clinic. Ending work keeps the record and its history.</summary>
public enum StaffStatus
{
    Active,
    Left,
}

/// <summary>
/// A person who works at the clinic, whether or not they have a login. The salary is a stored number only: nothing here
/// computes, deducts or pays anything. A record may be linked to the account (the membership) that person signs in with,
/// and the link is optional so a clinic can write its team down before anyone is invited.
/// </summary>
public class StaffMember
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public required string FullName { get; set; }

    public required string JobTitle { get; set; }

    /// <summary>Normalized E.164 by the PhoneNumber helper. Not unique: two people can share a family phone.</summary>
    public string? Phone { get; set; }

    public decimal MonthlySalaryEgp { get; set; }

    public DateOnly HiredOn { get; set; }

    public DateOnly? EndedOn { get; set; }

    public StaffStatus Status { get; set; } = StaffStatus.Active;

    /// <summary>The membership this person signs in with, when the clinic linked one. Never a user of another clinic.</summary>
    public Guid? MembershipId { get; set; }

    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// One salary change, oldest first in practice. A row is written when the staff record is created and on every change, so
/// the current salary is always the newest row; nothing here is a payment.
/// </summary>
public class StaffSalaryHistory
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid StaffMemberId { get; set; }

    public DateOnly EffectiveFrom { get; set; }

    public decimal MonthlySalaryEgp { get; set; }

    public Guid ChangedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// What a clinic admin did to a clinic-owned record: who, what, when, and the values before and after. Append-only: there
/// is no update or delete path in code, and the fields written here are only those the endpoints already return.
/// </summary>
public class ClinicAuditEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid ActorUserId { get; set; }

    public required string Entity { get; set; }

    public Guid EntityId { get; set; }

    public required string Action { get; set; }

    public string? BeforeJson { get; set; }

    public string? AfterJson { get; set; }

    public string? Reason { get; set; }

    public DateTime CreatedAt { get; set; }
}
