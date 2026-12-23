using Moonlight.Api.Features.Holidays;
using Moonlight.Api.Features.Insurance;
using Moonlight.Api.Features.Reviews;

namespace Moonlight.Api.Features.Catalog;

public sealed record SpecialtyDto(Guid Id, string Name, bool IsDental, string Slug);

public sealed record ClinicSummaryDto(Guid Id, string Slug, string Name, string City);

public sealed record DoctorSummaryDto(
    Guid Id,
    string Slug,
    string Name,
    string? PhotoUrl,
    SpecialtyDto Specialty,
    ClinicSummaryDto Clinic,
    int? YearsExperience,
    decimal? ConsultationFeeEgp,
    bool OffersVideo,
    IReadOnlyList<InsuranceProviderRefDto> InsuranceProviders,
    RatingDto? Rating,
    DateTime? NextAvailableAt,
    // The badge the patient sees next to the doctor's name. Always false while the clinic's doctorVerification switch is
    // off, and it drops by itself when the doctor's name, syndicate number or card photo changes after approval.
    bool Verified = false,
    // True when the doctor's own clinic lets patients save its doctors. The clients gate the heart on this, not on their
    // own copy of the deployment default: the switch is the clinic's, and a clinic that turned it on was showing a heart
    // the API then refused (B17).
    bool FavoritesEnabled = false);

public sealed record ClinicDetailDto(
    Guid Id,
    string Slug,
    string Name,
    string Address,
    string City,
    string Phone,
    double? Latitude,
    double? Longitude,
    string Timezone);

public sealed record PublicServiceDto(Guid Id, string Name, int DurationMinutes, decimal? PriceEgp);

public sealed record DoctorProfileDto(
    Guid Id,
    string Slug,
    string Name,
    string? Bio,
    string? PhotoUrl,
    SpecialtyDto Specialty,
    ClinicDetailDto Clinic,
    int? YearsExperience,
    decimal? ConsultationFeeEgp,
    IReadOnlyList<PublicServiceDto> Services,
    bool OffersVideo,
    IReadOnlyList<InsuranceProviderRefDto> InsuranceProviders,
    RatingDto? Rating,
    bool Verified = false,
    // The doctor's own clinic's favouriteDoctors switch: the heart on the profile follows this.
    bool FavoritesEnabled = false);

public sealed record PublicSlotDto(Guid Id, DateTime StartsAt, DateTime EndsAt, string Local);

public sealed record SlotDayDto(DateOnly Date, IReadOnlyList<PublicSlotDto> Slots);

// Why a date in the asked range has no open slots. Without it "closed on Fridays" and "no schedule published yet" are
// the same empty day, and the patient is told nothing.
public static class ClosedDayReasons
{
    public const string Holiday = "Holiday";

    /// <summary>The doctor himself is away that day, so his calendar is closed even when the clinic is open.</summary>
    public const string DoctorLeave = "DoctorLeave";
    public const string WeeklyClosed = "WeeklyClosed";
    public const string Full = "Full";
    public const string NotPublished = "NotPublished";
}

public sealed record ClosedDayDto(DateOnly Date, string Reason, string? Name);

public sealed record DoctorSlotsDto(
    Guid DoctorId,
    string Timezone,
    IReadOnlyList<SlotDayDto> Days,
    IReadOnlyList<ClosedDateDto> ClosedDates,
    IReadOnlyList<ClosedDayDto> ClosedDays);

// The clinic's public page: what the patient sees at /c/{slug}, and the platform's short link target.
public sealed record ClinicPageDto(
    Guid Id,
    string Slug,
    string Name,
    string Address,
    string City,
    string Region,
    string Phone,
    double? Latitude,
    double? Longitude,
    string Timezone,
    string? LogoUrl,
    string? CoverImageUrl,
    int Doctors,
    // Whether this clinic takes patient reports right now: the site and the app show the report link only when it does.
    bool ReportsEnabled);

/// <summary>
/// One city or markaz. <c>Name</c> is in the language the caller is reading; both names travel with it because the site
/// and the app label the list in Arabic while the clinic's own text columns hold the English value they filter by.
/// </summary>
public sealed record PlaceCityDto(Guid Id, string Name, string NameAr, string NameEn);

/// <summary>One governorate with its cities: what a patient picks from in their profile.</summary>
public sealed record PlaceGovernorateDto(
    Guid Id,
    // The governorate's stable key ("cairo", "dakahlia"): what a public page can address it by, and it does not move when
    // the name is translated or corrected.
    string Code,
    string Name,
    string NameAr,
    string NameEn,
    IReadOnlyList<PlaceCityDto> Cities);
