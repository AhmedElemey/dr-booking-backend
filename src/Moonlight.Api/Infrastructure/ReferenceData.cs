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

    // The branches Ahmed added on Dec 17, 2026, in the order he named them. They sit after the ten general branches and
    // before the dental ones, and none of them is a dental branch: a clinic that works in one of these keeps the plain
    // records, not the chart.
    public static readonly Guid PhysicalTherapyId = Guid.Parse("a1000000-0000-0000-0000-000000000111");
    public static readonly Guid NeurologyId = Guid.Parse("a1000000-0000-0000-0000-000000000112");
    public static readonly Guid GeneralSurgeryId = Guid.Parse("a1000000-0000-0000-0000-000000000113");
    public static readonly Guid GastroenterologyId = Guid.Parse("a1000000-0000-0000-0000-000000000114");
    public static readonly Guid ChestId = Guid.Parse("a1000000-0000-0000-0000-000000000115");
    public static readonly Guid EndocrinologyId = Guid.Parse("a1000000-0000-0000-0000-000000000116");
    public static readonly Guid NephrologyId = Guid.Parse("a1000000-0000-0000-0000-000000000117");
    public static readonly Guid ClinicalNutritionId = Guid.Parse("a1000000-0000-0000-0000-000000000118");
    public static readonly Guid PlasticSurgeryId = Guid.Parse("a1000000-0000-0000-0000-000000000119");
    public static readonly Guid AndrologyId = Guid.Parse("a1000000-0000-0000-0000-000000000120");
    public static readonly Guid RheumatologyId = Guid.Parse("a1000000-0000-0000-0000-000000000121");
    public static readonly Guid AllergyImmunologyId = Guid.Parse("a1000000-0000-0000-0000-000000000122");
    public static readonly Guid OncologyId = Guid.Parse("a1000000-0000-0000-0000-000000000123");
    public static readonly Guid HematologyId = Guid.Parse("a1000000-0000-0000-0000-000000000124");
    public static readonly Guid NeurosurgeryId = Guid.Parse("a1000000-0000-0000-0000-000000000125");
    public static readonly Guid SpeechTherapyId = Guid.Parse("a1000000-0000-0000-0000-000000000126");
    public static readonly Guid FamilyMedicineId = Guid.Parse("a1000000-0000-0000-0000-000000000127");

    // The dental branches: the chart and the dental consent forms belong to a clinic that works in one of these, and
    // nothing else. Kept as a set so a client can ask one question instead of matching names.
    public static readonly Guid[] DentalSpecialtyIds =
    [
        GeneralDentistryId, OrthodonticsId, PediatricId, EndodonticsId, CosmeticId, OralSurgeryId,
    ];

    public static bool IsDentalSpecialty(Guid specialtyId) => DentalSpecialtyIds.Contains(specialtyId);

    public static readonly Specialty[] Specialties =
    [
        new() { Id = GeneralDentistryId, NameEn = "General Dentistry", Slug = "general-dentistry", NameAr = "طب الأسنان العام", SortOrder = 100 },
        new() { Id = OrthodonticsId, NameEn = "Orthodontics", Slug = "orthodontics", NameAr = "تقويم الأسنان", SortOrder = 101 },
        new() { Id = PediatricId, NameEn = "Pediatric Dentistry", Slug = "pediatric-dentistry", NameAr = "طب أسنان الأطفال", SortOrder = 102 },
        new() { Id = EndodonticsId, NameEn = "Endodontics", Slug = "endodontics", NameAr = "علاج الجذور", SortOrder = 103 },
        new() { Id = CosmeticId, NameEn = "Cosmetic Dentistry", Slug = "cosmetic-dentistry", NameAr = "تجميل الأسنان", SortOrder = 104 },
        new() { Id = OralSurgeryId, NameEn = "Oral Surgery", Slug = "oral-surgery", NameAr = "جراحة الفم", SortOrder = 105 },
        new() { Id = InternalMedicineId, NameEn = "Internal Medicine", Slug = "internal-medicine", NameAr = "الباطنة", SortOrder = 10 },
        new() { Id = PediatricsId, NameEn = "Pediatrics", Slug = "pediatrics", NameAr = "طب الأطفال", SortOrder = 11 },
        new() { Id = DermatologyId, NameEn = "Dermatology", Slug = "dermatology", NameAr = "الجلدية", SortOrder = 13 },
        new() { Id = ObstetricsGynecologyId, NameEn = "Obstetrics and Gynecology", Slug = "obstetrics-and-gynecology", NameAr = "النساء والتوليد", SortOrder = 12 },
        new() { Id = OrthopedicsId, NameEn = "Orthopedics", Slug = "orthopedics", NameAr = "العظام", SortOrder = 14 },
        new() { Id = EarNoseThroatId, NameEn = "Ear, Nose and Throat", Slug = "ear-nose-and-throat", NameAr = "الأنف والأذن والحنجرة", SortOrder = 15 },
        new() { Id = OphthalmologyId, NameEn = "Ophthalmology", Slug = "ophthalmology", NameAr = "العيون", SortOrder = 16 },
        new() { Id = CardiologyId, NameEn = "Cardiology", Slug = "cardiology", NameAr = "القلب", SortOrder = 17 },
        new() { Id = PsychiatryId, NameEn = "Psychiatry", Slug = "psychiatry", NameAr = "الطب النفسي", SortOrder = 18 },
        new() { Id = UrologyId, NameEn = "Urology", Slug = "urology", NameAr = "المسالك البولية", SortOrder = 19 },
        new() { Id = PhysicalTherapyId, NameEn = "Physical Therapy", Slug = "physical-therapy", NameAr = "العلاج الطبيعي", SortOrder = 30 },
        new() { Id = NeurologyId, NameEn = "Neurology", Slug = "neurology", NameAr = "المخ والأعصاب", SortOrder = 31 },
        new() { Id = GeneralSurgeryId, NameEn = "General Surgery", Slug = "general-surgery", NameAr = "الجراحة العامة", SortOrder = 32 },
        new() { Id = GastroenterologyId, NameEn = "Gastroenterology & Hepatology", Slug = "gastroenterology-hepatology", NameAr = "الجهاز الهضمي والكبد", SortOrder = 33 },
        new() { Id = ChestId, NameEn = "Chest & Pulmonology", Slug = "chest-pulmonology", NameAr = "الصدر", SortOrder = 34 },
        new() { Id = EndocrinologyId, NameEn = "Diabetes & Endocrinology", Slug = "diabetes-endocrinology", NameAr = "السكر والغدد الصماء", SortOrder = 35 },
        new() { Id = NephrologyId, NameEn = "Nephrology", Slug = "nephrology", NameAr = "الكلى", SortOrder = 36 },
        new() { Id = ClinicalNutritionId, NameEn = "Clinical Nutrition", Slug = "clinical-nutrition", NameAr = "التغذية العلاجية", SortOrder = 37 },
        new() { Id = PlasticSurgeryId, NameEn = "Plastic Surgery", Slug = "plastic-surgery", NameAr = "جراحة التجميل", SortOrder = 38 },
        new() { Id = AndrologyId, NameEn = "Andrology & Infertility", Slug = "andrology-infertility", NameAr = "الذكورة والعقم", SortOrder = 39 },
        new() { Id = RheumatologyId, NameEn = "Rheumatology", Slug = "rheumatology", NameAr = "الروماتيزم", SortOrder = 40 },
        new() { Id = AllergyImmunologyId, NameEn = "Allergy & Immunology", Slug = "allergy-immunology", NameAr = "الحساسية والمناعة", SortOrder = 41 },
        new() { Id = OncologyId, NameEn = "Oncology", Slug = "oncology", NameAr = "الأورام", SortOrder = 42 },
        new() { Id = HematologyId, NameEn = "Hematology", Slug = "hematology", NameAr = "أمراض الدم", SortOrder = 43 },
        new() { Id = NeurosurgeryId, NameEn = "Neurosurgery", Slug = "neurosurgery", NameAr = "جراحة المخ والأعصاب", SortOrder = 44 },
        new() { Id = SpeechTherapyId, NameEn = "Speech Therapy", Slug = "speech-therapy", NameAr = "التخاطب", SortOrder = 45 },
        new() { Id = FamilyMedicineId, NameEn = "Family Medicine", Slug = "family-medicine", NameAr = "طب الأسرة", SortOrder = 46 },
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
