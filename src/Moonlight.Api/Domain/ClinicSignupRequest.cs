namespace Moonlight.Api.Domain;

// What a doctor sends from the "register your clinic" form. Nothing exists until a platform admin approves it: no clinic,
// no account and no doctor row (CS1, issue #290).
public enum ClinicSignupStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
}

public class ClinicSignupRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public required string DoctorNameAr { get; set; }

    public required string DoctorNameEn { get; set; }

    // Normalized with PhoneNumber.TryNormalize, the same way every other phone in the platform is stored.
    public required string Phone { get; set; }

    public Guid SpecialtyId { get; set; }

    public required string ClinicNameAr { get; set; }

    public required string ClinicNameEn { get; set; }

    public Guid GovernorateId { get; set; }

    public Guid CityId { get; set; }

    // The syndicate registration number as the doctor typed it: a number only, no card photo and no check. The card is
    // the existing doctorVerification flow, after the account exists.
    public required string SyndicateNumber { get; set; }

    public string? Note { get; set; }

    public ClinicSignupStatus Status { get; set; } = ClinicSignupStatus.Pending;

    public string? RejectReason { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? DecidedAt { get; set; }

    public Guid? DecidedByAdminId { get; set; }

    // The clinic the approval created. Set in the same transaction as the clinic, the owner and the request's own status.
    public Guid? CreatedClinicId { get; set; }
}
