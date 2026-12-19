namespace Moonlight.Api.Domain;

// Append-only audit trail for a patient's medical record: who looked at or changed what, in which clinic,
// and when. One row per action. Nothing updates or deletes these rows; the migration installs a trigger
// that rejects UPDATE and DELETE at the database level too.
public class MedicalRecordAccess
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid PatientUserId { get; set; }

    // Set when the row is about a family member's record rather than the account holder's. No foreign key,
    // for the same reason as ResourceId.
    public Guid? FamilyMemberId { get; set; }

    // No foreign key on purpose: the row has to outlive the record it describes.
    public Guid ResourceId { get; set; }

    public MedicalRecordResource Resource { get; set; }

    public Guid ActorUserId { get; set; }

    public User? Actor { get; set; }

    public MedicalRecordAction Action { get; set; }

    public DateTime CreatedAt { get; set; }
}

public enum MedicalRecordResource
{
    PatientRecord,
    Entry,
    Attachment,
    MedicalInfo,
    Chart,
    Prescription,
    Consent,
    TreatmentPlan,
}

public enum MedicalRecordAction
{
    Viewed,
    Created,
    Updated,
    Deleted,
    Uploaded,
    Replaced,
    Downloaded,
}
