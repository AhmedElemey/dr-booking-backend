namespace Moonlight.Api.Features.Places;

/// <summary>One city or markaz, with the governorate it sits in, in both languages.</summary>
public sealed record CityDto(Guid Id, Guid GovernorateId, string NameAr, string NameEn, int SortOrder, bool IsActive);

/// <summary>One governorate with every city in it: what the console's place screen and its forms read.</summary>
public sealed record GovernorateDto(
    Guid Id,
    string Code,
    string NameAr,
    string NameEn,
    int SortOrder,
    bool IsActive,
    IReadOnlyList<CityDto> Cities);

/// <summary>The whole place list, governorate by governorate.</summary>
public sealed record PlacesDto(IReadOnlyList<GovernorateDto> Governorates);

/// <summary>Adding a governorate, or correcting one. A code left out of an edit keeps the one it already has.</summary>
public sealed record SaveGovernorateDto(string? Code, string? NameAr, string? NameEn, int? SortOrder, bool? IsActive);

/// <summary>Adding a city, or correcting one: its governorate, its two names and whether the forms offer it.</summary>
public sealed record SaveCityDto(Guid? GovernorateId, string? NameAr, string? NameEn, int? SortOrder, bool? IsActive);
