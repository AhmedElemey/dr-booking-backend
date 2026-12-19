using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Features.Places;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Api.Features.Dashboard;

public sealed class ClinicManagementService(MoonlightDbContext db, DashboardScope scope, IPhotoStorage storage, PlacesService places, ILogger<ClinicManagementService> logger)
{
    public const int MaxImageBytes = 2 * 1024 * 1024;

    public async Task<ClinicDto> GetAsync(CancellationToken ct) => await ToDtoAsync(await scope.RequireClinicAsync(ct), ct);

    public async Task<ClinicDto> UpdateAsync(UpdateClinicDto request, CancellationToken ct)
    {
        // The clinic's governorate and city come from the platform's place list: the same rows the console uses, so the
        // two doors cannot put a clinic in different places.
        var place = await places.ResolveAsync(request.GovernorateId, request.CityId, request.Region, request.City, ct);
        new ValidationErrors()
            .RequireText(request.NameAr, "nameAr", 200)
            .RequireText(request.NameEn, "nameEn", 200)
            .RequireText(request.AddressAr, "addressAr", 500)
            .RequireText(request.AddressEn, "addressEn", 500)
            .RequireText(request.Phone, "phone", 30)
            .Require(place is not null, "city", "Choose the clinic's governorate and city from the platform's list.")
            .Require(request.Latitude is null or (>= -90 and <= 90), "latitude", "latitude must be between -90 and 90.")
            .Require(request.Longitude is null or (>= -180 and <= 180), "longitude", "longitude must be between -180 and 180.")
            .Require((request.Latitude is null) == (request.Longitude is null), "latitude", "latitude and longitude must be set together.")
            .ThrowIfAny();

        var clinic = await scope.RequireClinicAsync(ct);
        var logoUrl = ImageValue(request.LogoUrl, clinic.LogoUrl, "logoUrl");
        var coverUrl = ImageValue(request.CoverImageUrl, clinic.CoverImageUrl, "coverUrl");

        // Removing an image is an admin's call, the same as replacing one: staff edit the clinic's details, not what it shows.
        if (IsRemoval(request.LogoUrl) || IsRemoval(request.CoverImageUrl))
        {
            await scope.RequireClinicAdminAsync(ct);
        }

        clinic.NameAr = request.NameAr!.Trim();
        clinic.NameEn = request.NameEn!.Trim();
        clinic.AddressAr = request.AddressAr!.Trim();
        clinic.AddressEn = request.AddressEn!.Trim();
        clinic.City = place!.City.NameEn;
        // The city decides the governorate: the clinic page never sits without one, and the two ids are what the
        // patient's area-first search reads.
        clinic.Region = place.Governorate.NameEn;
        clinic.GovernorateId = place.Governorate.Id;
        clinic.CityId = place.City.Id;
        var previousLogo = clinic.LogoUrl;
        var previousCover = clinic.CoverImageUrl;
        clinic.LogoUrl = logoUrl;
        clinic.CoverImageUrl = coverUrl;
        clinic.Phone = request.Phone!.Trim();
        clinic.Latitude = request.Latitude;
        clinic.Longitude = request.Longitude;
        if (request.ShowPrices is not null)
        {
            clinic.ShowPrices = request.ShowPrices.Value;
        }

        await db.SaveChangesAsync(ct);
        // An image the update removed leaves storage too, after the row is saved, so a failed delete cannot cost the
        // clinic the image it is still showing.
        if (logoUrl is null && !string.IsNullOrWhiteSpace(previousLogo))
        {
            await DeleteStoredAsync(previousLogo, ct);
        }

        if (coverUrl is null && !string.IsNullOrWhiteSpace(previousCover))
        {
            await DeleteStoredAsync(previousCover, ct);
        }

        return await ToDtoAsync(clinic, ct);
    }

    /// <summary>Stores the clinic's logo (or cover) and points the clinic at it.</summary>
    public async Task<ClinicDto> UploadImageAsync(bool cover, IFormFile? file, string baseUrl, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        var clinic = await scope.RequireClinicAsync(ct);
        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "An image file is required.");
        }

        if (file.Length > MaxImageBytes)
        {
            throw ApiException.Validation("file", "The image must be 2 MB or smaller.");
        }

        await using var stream = file.OpenReadStream();
        var header = new byte[12];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        var extension = ImageSignature.Detect(header.AsSpan(0, read))
            ?? throw ApiException.Validation("file", "Only jpeg, png and webp images are accepted.");
        stream.Position = 0;

        var previousUrl = cover ? clinic.CoverImageUrl : clinic.LogoUrl;
        var kind = cover ? "cover" : "logo";
        var path = await storage.SaveAsync($"{clinic.Id:N}-{kind}-{Guid.NewGuid():N}.{extension}", stream, ct, PhotoRequest.ClinicsFolder);
        var url = baseUrl.TrimEnd('/') + path;
        if (cover)
        {
            clinic.CoverImageUrl = url;
        }
        else
        {
            clinic.LogoUrl = url;
        }

        await db.SaveChangesAsync(ct);
        if (!string.IsNullOrWhiteSpace(previousUrl) && !string.Equals(previousUrl, url, StringComparison.Ordinal))
        {
            await DeleteStoredAsync(previousUrl, ct);
        }

        return await ToDtoAsync(clinic, ct);
    }

    /// <summary>Takes the clinic's logo (or cover) off the clinic page and out of storage.</summary>
    public async Task<ClinicDto> ClearImageAsync(bool cover, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        var clinic = await scope.RequireClinicAsync(ct);
        var previousUrl = cover ? clinic.CoverImageUrl : clinic.LogoUrl;
        if (cover)
        {
            clinic.CoverImageUrl = null;
        }
        else
        {
            clinic.LogoUrl = null;
        }

        await db.SaveChangesAsync(ct);
        if (!string.IsNullOrWhiteSpace(previousUrl))
        {
            await DeleteStoredAsync(previousUrl, ct);
        }

        return await ToDtoAsync(clinic, ct);
    }

    // A clinic works in a specialty through its doctors: the dental chart and the dental consent forms belong to a
    // clinic that has a doctor in a dental branch, and to no other clinic.
    private async Task<ClinicDto> ToDtoAsync(Domain.Clinic clinic, CancellationToken ct)
    {
        // The team as it stands, the same condition the doctors list uses: a doctor whose user is no longer on this
        // clinic keeps his rows but is not on the team, so he cannot make the clinic a dental one either.
        var isDental = await db.Doctors.AnyAsync(
            d => d.ClinicId == clinic.Id
                && ReferenceData.DentalSpecialtyIds.Contains(d.SpecialtyId)
                && db.Memberships.Any(m => m.UserId == d.UserId && m.ClinicId == d.ClinicId),
            ct);
        return ToDto(clinic, isDental);
    }

    public static ClinicDto ToDto(Domain.Clinic c, bool isDental) => new(
        c.Id, c.NameAr, c.NameEn, c.Slug, c.Region, c.AddressAr, c.AddressEn, c.City, c.Latitude, c.Longitude, c.Phone, c.Timezone, c.IsActive, c.ShowPrices,
        c.LogoUrl, c.CoverImageUrl, isDental, c.GovernorateId, c.CityId);

    // The logo and cover are set by an upload and removed by an empty value, never by a link: anything else would put an
    // image from a host we do not control on the clinic's public page. The stored value echoed back is allowed so a form
    // that sends the whole clinic it loaded still saves.
    private static string? ImageValue(string? requested, string? stored, string field)
    {
        if (requested is null)
        {
            return stored;
        }

        var trimmed = requested.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        return string.Equals(trimmed, stored, StringComparison.Ordinal)
            ? stored
            : throw ApiException.Validation(field, "The image is changed by uploading a file, or removed by sending an empty value.");
    }

    private static bool IsRemoval(string? requested) => requested is not null && requested.Trim().Length == 0;

    // A failed delete must never cost the clinic the image it is showing, so the row is saved first and a storage error is logged.
    private async Task DeleteStoredAsync(string publicUrl, CancellationToken ct)
    {
        try
        {
            await storage.DeleteAsync(PhotoRequest.ClinicsFolder, publicUrl, ct);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The clinic image {PublicUrl} was left in storage.", publicUrl);
        }
    }
}
