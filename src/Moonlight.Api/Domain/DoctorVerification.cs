namespace Moonlight.Api.Domain;

/// <summary>Where one submission of a doctor's papers stands: waiting for the console, approved, or refused with a reason.</summary>
public enum DoctorVerificationStatus
{
    Pending,
    Approved,
    Rejected,
}

/// <summary>
/// One submission of a doctor's syndicate number and card photo, reviewed by the console. Verification belongs to the
/// person, not to one clinic's doctor row (Ahmed, Dec 21, 2026): a doctor who works in two clinics is one verified
/// person, and the badge follows him to both. <see cref="ClinicId"/> is the clinic that submitted the papers, which is
/// what the clinic's own screen shows and what the console filters on, and <see cref="DoctorId"/> is the row it was
/// submitted from, which is where the name in the fingerprint comes from.
///
/// Nothing is edited in place: a refused or superseded submission keeps its row and its dates, and a new submission is a
/// new row. The badge is never a column someone flips by hand: it is right when an approved row's
/// <see cref="Fingerprint"/> still matches the doctor's current name, syndicate number and card file, so changing any of
/// those three takes the badge away on its own and the console shows the doctor under "needs review".
/// </summary>
public class DoctorVerificationRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The clinic that submitted the papers: the clinic's own screen reads its own submissions only.</summary>
    public Guid ClinicId { get; set; }

    /// <summary>The person behind the papers. One pending submission per person, whichever clinic sends it.</summary>
    public Guid DoctorUserId { get; set; }

    /// <summary>The doctor row the papers were submitted from, whose name is part of the fingerprint.</summary>
    public Guid DoctorId { get; set; }

    /// <summary>The syndicate number as the doctor wrote it. Mandatory, at most 30 characters.</summary>
    public required string SyndicateNumber { get; set; }

    /// <summary>The card photo's key in the private bucket (folder <c>doctor-verification/</c>). Never a public URL.</summary>
    public required string CardFileKey { get; set; }

    public required string CardContentType { get; set; }

    public required string CardFileName { get; set; }

    public long CardBytes { get; set; }

    public DoctorVerificationStatus Status { get; set; } = DoctorVerificationStatus.Pending;

    public Guid SubmittedByUserId { get; set; }

    public DateTime SubmittedAt { get; set; }

    /// <summary>The console account that approved or refused it. Null while the submission is pending.</summary>
    public Guid? ReviewedByPlatformAdminId { get; set; }

    public DateTime? ReviewedAt { get; set; }

    /// <summary>Why the console refused it. Mandatory on a refusal, at most 500 characters.</summary>
    public string? RejectReason { get; set; }

    /// <summary>
    /// SHA-256 of the doctor's Arabic and English names, the syndicate number and the card file key at the moment of the
    /// decision. The badge is right only while the doctor's current data still hashes to this value.
    /// </summary>
    public required string Fingerprint { get; set; }
}
