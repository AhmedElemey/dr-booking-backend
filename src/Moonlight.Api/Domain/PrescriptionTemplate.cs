namespace Moonlight.Api.Domain;

/// <summary>
/// A doctor's own prescription template: a named list of drug lines he adds to a prescription in one tap (Ahmed,
/// Dec 22, 2026). A row belongs to one doctor in one clinic, so a doctor who works in two clinics keeps a list in each
/// and nobody else in the clinic can list, read or change it. A template holds no patient and no visit: it is a reusable
/// wording, never a record of care.
/// </summary>
public class PrescriptionTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    /// <summary>The doctor's own row in this clinic, never a user: the same person in another clinic is another doctor.</summary>
    public Guid DoctorId { get; set; }

    /// <summary>What the doctor calls it, e.g. «روشتة التهاب حلق». One name per doctor inside one clinic.</summary>
    public required string Name { get; set; }

    public Guid CreatedBy { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public List<PrescriptionTemplateItem> Items { get; set; } = [];
}

/// <summary>One drug line inside a template: the drug, then the dose, the frequency, how long and any instruction.</summary>
public class PrescriptionTemplateItem
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TemplateId { get; set; }

    /// <summary>The order the lines print in, 0 first.</summary>
    public int SortOrder { get; set; }

    public required string Drug { get; set; }

    public string? Dose { get; set; }

    public string? Frequency { get; set; }

    public string? Duration { get; set; }

    public string? Instructions { get; set; }
}
