namespace Moonlight.Api.Domain;

public class Specialty
{
    public Guid Id { get; set; }

    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    // The specialty's address in the platform's public pages (/specialties/{slug}): unique, from the English name, and it
    // does not follow a rename, so a link that has been printed or indexed keeps working (Ahmed, Dec 23, 2026).
    public required string Slug { get; set; }

    // The order the list is shown in: the general branches first, in Ahmed's order, then the dental ones. A smaller
    // number comes first, so a new specialty can be slotted in without renumbering the rest.
    public int SortOrder { get; set; }
}

public class Doctor
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    public User? User { get; set; }

    public Guid ClinicId { get; set; }

    public Clinic? Clinic { get; set; }

    public Guid SpecialtyId { get; set; }

    public Specialty? Specialty { get; set; }

    public required string Slug { get; set; }

    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    public string? BioAr { get; set; }

    public string? BioEn { get; set; }

    public string? PhotoUrl { get; set; }

    public int? YearsExperience { get; set; }

    public decimal? ConsultationFeeEgp { get; set; }

    public bool IsPublished { get; set; }

    public bool OffersVideo { get; set; }

    // Whether the doctor's fee and his services' prices show in the public API. His own call: a doctor who would rather
    // the patient ask at the clinic keeps his prices to himself, and booking works exactly the same without them. A
    // clinic or platform that hides its prices hides his too, whatever this says.
    public bool ShowPrices { get; set; } = true;

    public DateTime CreatedAt { get; set; }
}

public class Service
{
    public const int MinDurationMinutes = 15;
    public const int MaxDurationMinutes = 240;

    public Guid Id { get; set; } = Guid.NewGuid();

    // The clinic this service belongs to (its doctor's clinic): the query filter reads it.
    public Guid ClinicId { get; set; }

    public Guid DoctorId { get; set; }

    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    public int DurationMinutes { get; set; }

    public decimal? PriceEgp { get; set; }

    public bool IsActive { get; set; } = true;
}
