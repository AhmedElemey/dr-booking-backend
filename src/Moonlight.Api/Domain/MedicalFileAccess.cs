namespace Moonlight.Api.Domain;

// Audit trail for patient medical files (the file attached to a record entry). One row each time a
// file is uploaded, replaced, downloaded or deleted: who did it, for which patient and clinic, and when.
// Append-only: nothing updates or deletes these rows.
public class MedicalFileAccess
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // No foreign key on purpose: the row has to survive the record entry being deleted.
    public Guid RecordEntryId { get; set; }

    public Guid PatientUserId { get; set; }

    public Guid ClinicId { get; set; }

    public Guid ActorUserId { get; set; }

    public User? Actor { get; set; }

    public MedicalFileAction Action { get; set; }

    public DateTime CreatedAt { get; set; }
}

public enum MedicalFileAction
{
    Uploaded,
    Replaced,
    Downloaded,
    Deleted,
}
