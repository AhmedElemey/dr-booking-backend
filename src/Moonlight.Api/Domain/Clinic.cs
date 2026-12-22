namespace Moonlight.Api.Domain;

public class Clinic
{
    public const string DefaultTimezone = "Africa/Cairo";

    public Guid Id { get; set; } = Guid.NewGuid();

    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    // The clinic's address in the platform's links (/c/{slug}): unique across the platform, from the English name.
    public required string Slug { get; set; }

    // The governorate the clinic is in. City is the town, region is what the patient searches by, so Mansoura is in Dakahlia.
    public required string Region { get; set; }

    public required string AddressAr { get; set; }

    public required string AddressEn { get; set; }

    public required string City { get; set; }

    // The place the clinic sits in, from the platform's own list. City and Region above stay as the display copy the
    // catalogue and the searches read, and are kept in step with these two rows whenever a clinic is created or
    // corrected. They are nullable because clinics created before the list existed get theirs from the migration, and a
    // clinic whose town the seed does not know keeps its text until the console places it.
    public Guid? GovernorateId { get; set; }

    public Guid? CityId { get; set; }

    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    public required string Phone { get; set; }

    public string Timezone { get; set; } = DefaultTimezone;

    public bool IsActive { get; set; } = true;

    // Fixed booking deposit for this clinic, set by the platform admin. When null the deployment's
    // clinic.config.json amount applies.
    public decimal? DepositAmountEgp { get; set; }

    // The clinic's no-show rule: how many no-shows inside the window put a patient on the red list, and whether the rule
    // blocks the account by itself when the count reaches the limit. The clinic admin sets the three; the switch that
    // turns the rule on is the platform's (console), like patientBlock.
    public int NoShowLimit { get; set; } = 3;

    public int NoShowWindowMonths { get; set; } = 6;

    public bool NoShowAutoBlock { get; set; }

    // The most the clinic's admin lets a treatment-plan discount take off a plan, in percent. The admin sets it; the platform's
    // own ceiling (50) always stands above it (F8, Dec 22, 2026).
    public decimal MaxPlanDiscountPercent { get; set; } = 20m;

    // When false, public catalog responses hide consultation and service prices.
    public bool ShowPrices { get; set; } = true;

    // The clinic page's own branding: a logo and a cover image, nothing else. The platform's colours and logo are the platform's.
    public string? LogoUrl { get; set; }

    public string? CoverImageUrl { get; set; }

    public DateTime CreatedAt { get; set; }
}
