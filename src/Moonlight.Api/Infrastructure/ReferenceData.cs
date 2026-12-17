using Moonlight.Api.Domain;

namespace Moonlight.Api.Infrastructure;

// Reference data that ships with every environment.
public static class ReferenceData
{
    public static readonly Guid GeneralDentistryId = Guid.Parse("a1000000-0000-0000-0000-000000000001");
    public static readonly Guid OrthodonticsId = Guid.Parse("a1000000-0000-0000-0000-000000000002");
    public static readonly Guid PediatricId = Guid.Parse("a1000000-0000-0000-0000-000000000003");
    public static readonly Guid EndodonticsId = Guid.Parse("a1000000-0000-0000-0000-000000000004");
    public static readonly Guid CosmeticId = Guid.Parse("a1000000-0000-0000-0000-000000000005");
    public static readonly Guid OralSurgeryId = Guid.Parse("a1000000-0000-0000-0000-000000000006");

    // The platform is for every specialty: these ten are the general branches a patient can pick, and dentistry
    // keeps its six branches above. The dental ids never change because existing doctors point at them.
    public static readonly Guid InternalMedicineId = Guid.Parse("a1000000-0000-0000-0000-000000000101");
    public static readonly Guid PediatricsId = Guid.Parse("a1000000-0000-0000-0000-000000000102");
    public static readonly Guid DermatologyId = Guid.Parse("a1000000-0000-0000-0000-000000000103");
    public static readonly Guid ObstetricsGynecologyId = Guid.Parse("a1000000-0000-0000-0000-000000000104");
    public static readonly Guid OrthopedicsId = Guid.Parse("a1000000-0000-0000-0000-000000000105");
    public static readonly Guid EarNoseThroatId = Guid.Parse("a1000000-0000-0000-0000-000000000106");
    public static readonly Guid OphthalmologyId = Guid.Parse("a1000000-0000-0000-0000-000000000107");
    public static readonly Guid CardiologyId = Guid.Parse("a1000000-0000-0000-0000-000000000108");
    public static readonly Guid PsychiatryId = Guid.Parse("a1000000-0000-0000-0000-000000000109");
    public static readonly Guid UrologyId = Guid.Parse("a1000000-0000-0000-0000-000000000110");

    // The dental branches: the chart and the dental consent forms belong to a clinic that works in one of these, and
    // nothing else. Kept as a set so a client can ask one question instead of matching names.
    public static readonly Guid[] DentalSpecialtyIds =
    [
        GeneralDentistryId, OrthodonticsId, PediatricId, EndodonticsId, CosmeticId, OralSurgeryId,
    ];

    public static bool IsDentalSpecialty(Guid specialtyId) => DentalSpecialtyIds.Contains(specialtyId);

    public static readonly Specialty[] Specialties =
    [
        new() { Id = GeneralDentistryId, NameEn = "General Dentistry", NameAr = "طب الأسنان العام", SortOrder = 20 },
        new() { Id = OrthodonticsId, NameEn = "Orthodontics", NameAr = "تقويم الأسنان", SortOrder = 21 },
        new() { Id = PediatricId, NameEn = "Pediatric Dentistry", NameAr = "طب أسنان الأطفال", SortOrder = 22 },
        new() { Id = EndodonticsId, NameEn = "Endodontics", NameAr = "علاج الجذور", SortOrder = 23 },
        new() { Id = CosmeticId, NameEn = "Cosmetic Dentistry", NameAr = "تجميل الأسنان", SortOrder = 24 },
        new() { Id = OralSurgeryId, NameEn = "Oral Surgery", NameAr = "جراحة الفم", SortOrder = 25 },
        new() { Id = InternalMedicineId, NameEn = "Internal Medicine", NameAr = "الباطنة", SortOrder = 10 },
        new() { Id = PediatricsId, NameEn = "Pediatrics", NameAr = "طب الأطفال", SortOrder = 11 },
        new() { Id = DermatologyId, NameEn = "Dermatology", NameAr = "الجلدية", SortOrder = 13 },
        new() { Id = ObstetricsGynecologyId, NameEn = "Obstetrics and Gynecology", NameAr = "النساء والتوليد", SortOrder = 12 },
        new() { Id = OrthopedicsId, NameEn = "Orthopedics", NameAr = "العظام", SortOrder = 14 },
        new() { Id = EarNoseThroatId, NameEn = "Ear, Nose and Throat", NameAr = "الأنف والأذن والحنجرة", SortOrder = 15 },
        new() { Id = OphthalmologyId, NameEn = "Ophthalmology", NameAr = "العيون", SortOrder = 16 },
        new() { Id = CardiologyId, NameEn = "Cardiology", NameAr = "القلب", SortOrder = 17 },
        new() { Id = PsychiatryId, NameEn = "Psychiatry", NameAr = "الطب النفسي", SortOrder = 18 },
        new() { Id = UrologyId, NameEn = "Urology", NameAr = "المسالك البولية", SortOrder = 19 },
    ];

    // The seeded city list a clinic's city must come from.
    public static readonly string[] Cities =
    [
        "Cairo",
        "Giza",
        "Alexandria",
        "Mansoura",
        "Tanta",
        "Port Said",
        "Suez",
        "Ismailia",
        "Luxor",
        "Aswan",
        "Hurghada",
        "Sharm El Sheikh",
    ];

    // The governorates the platform's cities sit in, so a patient can search by region and not only by town.
    public static readonly string[] Regions =
    [
        "Cairo",
        "Giza",
        "Alexandria",
        "Dakahlia",
        "Gharbia",
        "Port Said",
        "Suez",
        "Ismailia",
        "Luxor",
        "Aswan",
        "Red Sea",
        "South Sinai",
    ];

    // The region a city belongs to: the default a clinic gets when it names only its city.
    public static string RegionOf(string city) => city switch
    {
        "Mansoura" => "Dakahlia",
        "Tanta" => "Gharbia",
        "Hurghada" => "Red Sea",
        "Sharm El Sheikh" => "South Sinai",
        _ => city,
    };
}
