namespace Moonlight.Api.Features.Dashboard;

public sealed record ManagedDoctorDto(
    Guid Id,
    Guid ClinicId,
    // The person behind the doctor: what a removal of their membership is addressed to.
    Guid UserId,
    Guid SpecialtyId,
    string Slug,
    string NameAr,
    string NameEn,
    string? BioAr,
    string? BioEn,
    string? PhotoUrl,
    int? YearsExperience,
    decimal? ConsultationFeeEgp,
    bool IsPublished,
    bool OffersVideo,
    IReadOnlyList<Features.Insurance.InsuranceProviderRefDto> InsuranceProviders,
    bool ShowPrices);

public sealed record UpdateDoctorDto(
    string? NameAr,
    string? NameEn,
    string? BioAr,
    string? BioEn,
    int? YearsExperience,
    decimal? ConsultationFeeEgp,
    Guid? SpecialtyId,
    bool? IsPublished,
    bool? OffersVideo = null,
    // His own switch: the doctor sets it himself, and the clinic admin may set it for any doctor of the clinic.
    // Reception may not touch it.
    bool? ShowPrices = null);

/// <summary>
/// A doctor the clinic admin adds to his own clinic from the dashboard: the phone number decides whether this is a new
/// account or a doctor who already works somewhere else. The clinic itself is never in the body; it is the session's.
/// </summary>
public sealed record CreateManagedDoctorDto(
    string? Phone,
    string? NameAr,
    string? NameEn,
    Guid? SpecialtyId,
    decimal? ConsultationFeeEgp);

// Null after a delete: the doctor has no photo, which is a normal state, not an empty string.
public sealed record PhotoUrlDto(string? PhotoUrl);

public sealed record ManagedServiceDto(Guid Id, string NameAr, string NameEn, int DurationMinutes, decimal? PriceEgp, bool IsActive);

public sealed record ServiceInputDto(string? NameAr, string? NameEn, int? DurationMinutes, decimal? PriceEgp, bool? IsActive);

public sealed record ClinicDto(
    Guid Id,
    string NameAr,
    string NameEn,
    string Slug,
    string Region,
    string AddressAr,
    string AddressEn,
    string City,
    double? Latitude,
    double? Longitude,
    string Phone,
    string Timezone,
    bool IsActive,
    bool ShowPrices,
    string? LogoUrl,
    string? CoverImageUrl,
    bool IsDental,
    Guid? GovernorateId = null,
    Guid? CityId = null);

public sealed record UpdateClinicDto(
    string? NameAr,
    string? NameEn,
    string? AddressAr,
    string? AddressEn,
    string? City,
    string? Region,
    string? Phone,
    double? Latitude,
    double? Longitude,
    bool? ShowPrices,
    string? LogoUrl,
    string? CoverImageUrl,
    // The clinic's place, from the platform's list. The owner picks it here; the server checks it against the same list
    // the console uses, so a clinic cannot be moved to a town the platform does not have (item 13).
    Guid? GovernorateId = null,
    Guid? CityId = null);

public sealed record ManagedSlotDto(
    Guid Id,
    Guid DoctorId,
    DateTime StartsAt,
    DateTime EndsAt,
    DateTimeOffset StartsAtLocal,
    Domain.SlotStatus Status,
    Guid? AppointmentId,
    string? PatientName,
    string? PatientPhone);

public sealed record CreateSlotDto(DateTimeOffset? StartsAt, DateTimeOffset? EndsAt);

public sealed record BulkSlotsDto(
    DateOnly? FromDate,
    DateOnly? ToDate,
    List<DayOfWeek>? DaysOfWeek,
    TimeOnly? StartTime,
    TimeOnly? EndTime,
    int? SlotMinutes);

public sealed record SkippedSlotDto(DateTime? StartsAt, DateTime? EndsAt, string Local, string Reason);

public sealed record BulkSlotsResultDto(int Created, int Skipped, IReadOnlyList<SkippedSlotDto> SkippedSlots);

public sealed record DeleteSlotsResultDto(int Deleted, int SkippedReserved, int SkippedWithVisit);
