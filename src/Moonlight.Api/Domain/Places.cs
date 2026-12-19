namespace Moonlight.Api.Domain;

/// <summary>
/// A governorate of Egypt. The platform ships all 27 with their cities and markaz as seed data, and the console adds and
/// corrects them from then on, so a new town is a row and not a code change. A clinic points at a city here instead of
/// carrying free text, which is what let "Mansoura" written two ways split the patient search (item 13).
/// </summary>
public class Governorate
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The stable key the seed and the clinic migration find a governorate by: "cairo", "dakahlia".</summary>
    public required string Code { get; set; }

    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    public int SortOrder { get; set; }

    // A governorate the platform stops serving is switched off rather than deleted: clinics still point at it.
    public bool IsActive { get; set; } = true;
}

/// <summary>
/// A city or markaz inside a governorate: the unit a clinic sits in and the unit a patient picks in their profile.
/// The name is kept in both languages, because the site and the app show it in the language the patient is reading.
/// </summary>
public class City
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid GovernorateId { get; set; }

    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    public int SortOrder { get; set; }

    // Switching a city off takes it out of the forms without breaking the clinics already in it.
    public bool IsActive { get; set; } = true;
}
