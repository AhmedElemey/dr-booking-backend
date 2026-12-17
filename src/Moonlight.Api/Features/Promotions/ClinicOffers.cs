using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Promotions;

/// <summary>
/// One of the clinic's own coupons as its dashboard lists it, with where its home-screen request stands. A coupon with no
/// <c>HomeState</c> was never sent for the home screen; it still works in booking either way.
/// </summary>
public sealed record ClinicOfferDto(
    Guid CouponId,
    string Code,
    string TitleAr,
    string TitleEn,
    CouponDiscountType DiscountType,
    decimal Value,
    decimal? MaxDiscountEgp,
    DateOnly ValidFrom,
    DateOnly ValidTo,
    bool IsPublic,
    bool IsActive,
    int RedemptionsCount,
    HomeOfferState? HomeState,
    DateTime? RequestedAt,
    DateTime? StartsAt,
    DateTime? EndsAt,
    string? BannerUrl,
    // The console's reason when it turned the offer down, so the clinic knows what to change rather than guessing.
    string? DecisionNote,
    DateTime? DecidedAt);

/// <summary>
/// The clinic's side of the home screen's offers: it asks for one of its coupons to appear there, and it reads the console's
/// answer. Whether the offer actually appears is the console's call, not the clinic's.
/// </summary>
public sealed class ClinicOffersService(MoonlightDbContext db, DashboardScope scope, TimeProvider clock)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<List<ClinicOfferDto>> ListAsync(CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var coupons = await db.Coupons.AsNoTracking()
            .Where(c => c.ClinicId == clinicId)
            .OrderByDescending(c => c.CreatedAt).ThenBy(c => c.Id)
            .ToListAsync(ct);
        var offers = await db.HomeOffers.AsNoTracking()
            .Where(o => o.ClinicId == clinicId)
            .ToDictionaryAsync(o => o.CouponId, ct);
        return coupons.Select(c =>
        {
            var offer = offers.GetValueOrDefault(c.Id);
            return new ClinicOfferDto(
                c.Id,
                c.Code,
                c.TitleAr,
                c.TitleEn,
                c.DiscountType,
                c.Value,
                c.MaxDiscountEgp,
                c.ValidFrom,
                c.ValidTo,
                c.IsPublic,
                c.IsActive,
                c.RedemptionsCount,
                offer?.State,
                offer?.CreatedAt,
                offer?.StartsAt,
                offer?.EndsAt,
                offer?.BannerUrl,
                offer?.DecisionNote,
                offer?.DecidedAt);
        }).ToList();
    }

    /// <summary>
    /// Asks for one of the clinic's coupons to appear on the home screen. Asking twice is not an error: an offer the console
    /// turned down goes back in the queue with the clinic's change, and one already waiting or approved stays as it is.
    /// </summary>
    public async Task<ClinicOfferDto> RequestHomeAsync(Guid couponId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var coupon = await db.Coupons.AsNoTracking().FirstOrDefaultAsync(c => c.Id == couponId && c.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();
        // The home screen shows offers to patients, so only a coupon the clinic has published can be asked for.
        if (!coupon.IsPublic)
        {
            throw ApiException.Validation("couponId", "Publish the coupon to your patients before asking for it on the home screen.");
        }

        var offer = await db.HomeOffers.FirstOrDefaultAsync(o => o.CouponId == couponId, ct);
        if (offer is null)
        {
            // A new request joins the end of the console's order, the same way a new offer does.
            var next = (await db.HomeOffers.AsNoTracking().Select(o => (int?)o.SortOrder).MaxAsync(ct) ?? 0) + 10;
            offer = new HomeOffer
            {
                CouponId = couponId,
                ClinicId = clinicId,
                State = HomeOfferState.Pending,
                SortOrder = next,
                CreatedAt = Now,
            };
            db.HomeOffers.Add(offer);
            await db.SaveChangesAsync(ct);
        }
        else if (offer.State == HomeOfferState.Hidden)
        {
            // Asking again after a refusal puts it back in front of the console, and the old reason goes with it.
            offer.State = HomeOfferState.Pending;
            offer.DecisionNote = null;
            offer.DecidedBy = null;
            offer.DecidedAt = null;
            offer.CreatedAt = Now;
            await db.SaveChangesAsync(ct);
        }

        return (await ListAsync(ct)).Single(c => c.CouponId == couponId);
    }

}

[ApiController]
[Route("api/v1/dashboard/offers")]
[Authorize(Policy = ClinicAdminOrStaffPolicy.Name)]
[RequireFeature(FeatureKeys.Promotions)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardOffersController(ClinicOffersService offers) : ControllerBase
{
    /// <summary>The clinic's coupons with the state of each one's home-screen request, and the console's reason when it said no.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<ClinicOfferDto>), StatusCodes.Status200OK)]
    public Task<List<ClinicOfferDto>> List(CancellationToken ct) => offers.ListAsync(ct);

    /// <summary>Ask for one of the clinic's coupons to appear on the home screen. The console still decides.</summary>
    [HttpPost("{couponId:guid}/request-home")]
    [ProducesResponseType(typeof(ClinicOfferDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<ClinicOfferDto> RequestHome(Guid couponId, CancellationToken ct) => offers.RequestHomeAsync(couponId, ct);
}
