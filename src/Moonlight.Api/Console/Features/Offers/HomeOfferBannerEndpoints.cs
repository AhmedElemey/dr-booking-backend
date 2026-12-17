using System.Net.Mime;

using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Api.Console.Features.Offers;

/// <summary>The offer's banner as the console holds it, null when the card draws without one.</summary>
public sealed record OfferBannerDto(Guid OfferId, string? BannerUrl);

/// <summary>
/// The offer's banner image: the wide picture the app and the site draw on top of the offer card. Stored like a doctor's
/// photo or a clinic's logo, in its own folder, and served from the same public path.
/// </summary>
public sealed class HomeOfferBannerService(MoonlightDbContext db, CurrentUser current, AuditLog audit, IPhotoStorage storage, TimeProvider clock)
{
    /// <summary>2 MB, the same ceiling the clinic's own images have.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<OfferBannerDto> UploadAsync(Guid id, IFormFile? file, string baseUrl, CancellationToken ct)
    {
        var offer = await LoadAsync(id, ct);
        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "An image file is required.");
        }

        if (file.Length > MaxBytes)
        {
            throw ApiException.Validation("file", "The image must be 2 MB or smaller.");
        }

        await using var stream = file.OpenReadStream();
        var header = new byte[12];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        var extension = ImageSignature.Detect(header.AsSpan(0, read))
            ?? throw ApiException.Validation("file", "Only jpeg, png and webp images are accepted.");
        stream.Position = 0;

        var previous = offer.BannerUrl;
        var path = await storage.SaveAsync($"offer-{offer.Id:N}-{Guid.NewGuid():N}.{extension}", stream, ct, PhotoRequest.OffersFolder);
        var url = baseUrl.TrimEnd('/') + path;
        offer.BannerUrl = url;
        audit.Add(await ActorAsync(ct), "offer.banner", offer.ClinicId, new { offerId = offer.Id, couponId = offer.CouponId, from = previous, to = url });
        await db.SaveChangesAsync(ct);
        if (!string.IsNullOrWhiteSpace(previous) && !string.Equals(previous, url, StringComparison.Ordinal))
        {
            await storage.DeleteAsync(PhotoRequest.OffersFolder, previous, ct);
        }

        return new OfferBannerDto(offer.Id, offer.BannerUrl);
    }

    /// <summary>Takes the banner off the offer and out of storage, so the card goes back to the way it draws without one.</summary>
    public async Task<OfferBannerDto> ClearAsync(Guid id, CancellationToken ct)
    {
        var offer = await LoadAsync(id, ct);
        var previous = offer.BannerUrl;
        offer.BannerUrl = null;
        audit.Add(await ActorAsync(ct), "offer.banner.cleared", offer.ClinicId, new { offerId = offer.Id, couponId = offer.CouponId, from = previous });
        await db.SaveChangesAsync(ct);
        if (!string.IsNullOrWhiteSpace(previous))
        {
            await storage.DeleteAsync(PhotoRequest.OffersFolder, previous, ct);
        }

        return new OfferBannerDto(offer.Id, null);
    }

    private async Task<HomeOffer> LoadAsync(Guid id, CancellationToken ct) =>
        await db.HomeOffers.FirstOrDefaultAsync(o => o.Id == id, ct) ?? throw ApiException.NotFound();

    private async Task<string> ActorAsync(CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == current.Id).Select(u => u.Email).FirstOrDefaultAsync(ct)
        ?? current.Id.ToString();
}

public static class HomeOfferBannerEndpoints
{
    public static void MapOfferBanners(this RouteGroupBuilder api)
    {
        var banners = api.MapGroup("offers").WithTags("Offers");

        // The banner on top of the offer card: multipart field "file", jpeg/png/webp, at most 2 MB.
        banners.MapPost("{id:guid}/banner", async (Guid id, IFormFile? file, HomeOfferBannerService service, HttpRequest request, CancellationToken ct) =>
            await service.UploadAsync(id, file, $"{request.Scheme}://{request.Host}", ct))
            // This is a token-authenticated JSON API with no browser form on this route, so there is no antiforgery
            // middleware to validate the upload; without this the minimal API refuses the endpoint when it is called.
            .DisableAntiforgery()
            .Accepts<IFormFile>("multipart/form-data")
            .Produces<OfferBannerDto>(StatusCodes.Status200OK, MediaTypeNames.Application.Json);

        // Without a banner the card draws the way it does today.
        banners.MapDelete("{id:guid}/banner", (Guid id, HomeOfferBannerService service, CancellationToken ct) =>
            service.ClearAsync(id, ct));
    }
}
