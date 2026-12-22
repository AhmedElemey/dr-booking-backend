namespace Moonlight.Api.Domain;

public enum ClinicPatientSource
{
    /// <summary>Came in through a file the clinic's admin uploaded.</summary>
    Import,

    /// <summary>Typed in by hand.</summary>
    Manual,
}

/// <summary>
/// A person on a clinic's own patient list: the name and phone the clinic wrote down, whether or not they have ever had a
/// visit here or an account on the platform. The row is the clinic's own note and opens nothing: the medical file, the
/// records and the attachments keep their visit-based rule, so a roster row alone never reaches another clinic's data.
/// </summary>
public class ClinicPatient
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    /// <summary>The name as the clinic's file has it. The platform account's own name is never copied here.</summary>
    public required string DisplayName { get; set; }

    /// <summary>The normalised Egyptian mobile in E.164 form.</summary>
    public required string Phone { get; set; }

    public ClinicPatientSource Source { get; set; }

    /// <summary>Null at import and always null today: a row is matched to an account by its phone when that person books, never linked up front.</summary>
    public Guid? PatientUserId { get; set; }

    public Guid AddedByUserId { get; set; }

    public DateTime AddedAt { get; set; }
}
