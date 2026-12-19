using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Api.Features.Catalog;

[ApiController]
[Route("api/v1")]
[AllowAnonymous]
[Produces(MediaTypeNames.Application.Json)]
public class CatalogController(CatalogService catalog) : ControllerBase
{
    /// <summary>List specialties (localized by Accept-Language).</summary>
    [HttpGet("specialties")]
    [ProducesResponseType(typeof(List<SpecialtyDto>), StatusCodes.Status200OK)]
    public Task<List<SpecialtyDto>> Specialties(CancellationToken ct) => catalog.SpecialtiesAsync(ct);

    /// <summary>The governorates and cities of the platform's place list (localized by Accept-Language): what a patient picks in their profile.</summary>
    [HttpGet("places")]
    [ProducesResponseType(typeof(List<PlaceGovernorateDto>), StatusCodes.Status200OK)]
    public Task<List<PlaceGovernorateDto>> Places(CancellationToken ct) => catalog.PlacesAsync(ct);

    /// <summary>Distinct cities of active clinics that have published doctors.</summary>
    [HttpGet("cities")]
    [ProducesResponseType(typeof(List<string>), StatusCodes.Status200OK)]
    public Task<List<string>> Cities(CancellationToken ct) => catalog.CitiesAsync(ct);

    /// <summary>Distinct governorates of active clinics that have published doctors.</summary>
    [HttpGet("regions")]
    [ProducesResponseType(typeof(List<string>), StatusCodes.Status200OK)]
    public Task<List<string>> Regions(CancellationToken ct) => catalog.RegionsAsync(ct);

    /// <summary>Search published doctors by specialty, region, city, clinic and name, and (insurance feature) accepted insurance provider. <c>nearGovernorateId</c> and <c>nearCityId</c> put the caller's own area first without hiding anyone else. Needs sign-in when the guestBrowsing feature is off (401).</summary>
    [HttpGet("doctors")]
    [RequireSignInUnlessGuestBrowsing]
    [ProducesResponseType(typeof(PagedResult<DoctorSummaryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public Task<PagedResult<DoctorSummaryDto>> Doctors(
        Guid? specialtyId,
        string? city,
        string? region,
        string? clinic,
        string? q,
        Guid? insuranceProviderId,
        Guid? nearGovernorateId,
        Guid? nearCityId,
        int? page,
        int? pageSize,
        CancellationToken ct) =>
        catalog.SearchDoctorsAsync(
            specialtyId, city, region, clinic, q, insuranceProviderId, nearGovernorateId, nearCityId, PageRequest.Create(page, pageSize), ct);

    /// <summary>An active clinic by its slug: the page a patient lands on from /c/{slug}.</summary>
    [HttpGet("clinics/{slug}")]
    [RequireSignInUnlessGuestBrowsing]
    [ProducesResponseType(typeof(ClinicPageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<ClinicPageDto> Clinic(string slug, CancellationToken ct) => catalog.GetClinicAsync(slug, ct);

    /// <summary>Public doctor profile with clinic info and active services. Accepts the doctor's id or slug.</summary>
    [HttpGet("doctors/{idOrSlug}")]
    [RequireSignInUnlessGuestBrowsing]
    [ProducesResponseType(typeof(DoctorProfileDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<DoctorProfileDto> Doctor(string idOrSlug, CancellationToken ct) => catalog.GetDoctorAsync(idOrSlug, ct);

    /// <summary>Open slots of a published doctor, grouped by clinic-local day. <c>from</c>/<c>to</c> are clinic-local dates, at most 14 days.</summary>
    [HttpGet("doctors/{idOrSlug}/slots")]
    [RequireSignInUnlessGuestBrowsing]
    [ProducesResponseType(typeof(DoctorSlotsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<DoctorSlotsDto> Slots(string idOrSlug, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        catalog.GetOpenSlotsAsync(idOrSlug, from, to, ct);
}
