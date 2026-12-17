using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Offers;

/// <summary>One clinic offer as the console's home-offers screen lists it.</summary>
public sealed record HomeOfferRowDto(
    Guid Id,
    Guid CouponId,
    Guid? ClinicId,
    string? ClinicNameAr,
    string? ClinicNameEn,
    string? ClinicSlug,
    string Code,
    string TitleAr,
    string TitleEn,
    CouponDiscountType DiscountType,
    decimal Value,
    decimal? MaxDiscountEgp,
    DateOnly ValidFrom,
    DateOnly ValidTo,
    bool IsActive,
    HomeOfferState State,
    int SortOrder,
    DateTime? StartsAt,
    DateTime? EndsAt,
    string? BannerUrl,
    DateTime CreatedAt,
    string? DecidedBy,
    DateTime? DecidedAt,
    // The console's short reason when it hid the offer; the clinic reads it in its dashboard.
    string? DecisionNote,
    // A platform coupon has no clinic: the row says how many clinics it reaches instead of naming one.
    bool PlatformOffer = false,
    bool AppliesToAllClinics = false,
    int ClinicCount = 0);

/// <summary>The console's short reason for hiding an offer, which the clinic reads in its dashboard.</summary>
public sealed record HomeOfferDecisionDto(string? Note);

public sealed record HomeOfferOrderDto(int? SortOrder);

public sealed record HomeOfferPeriodDto(DateTime? StartsAt, DateTime? EndsAt);

/// <summary>
/// The console's control over the home screen's offers: which clinic offers appear there, in what order, and from when to
/// when. Approval is about display only: a clinic's coupon works in booking before and after it, and the discount it
/// carries never changes here.
/// </summary>
public sealed class HomeOfferAdminService(MoonlightDbContext db, CurrentUser current, AuditLog audit, TimeProvider clock)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<PagedResult<HomeOfferRowDto>> ListAsync(PageRequest page, HomeOfferState? state, string? search, CancellationToken ct)
    {
        var query = db.HomeOffers.AsNoTracking()
            .Join(db.Coupons.AsNoTracking(), o => o.CouponId, c => c.Id, (o, c) => new { Offer = o, Coupon = c });

        if (state is { } wanted)
        {
            query = query.Where(x => x.Offer.State == wanted);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var upper = term.ToUpperInvariant();
            query = query.Where(x => x.Coupon.Code.Contains(upper)
                || x.Coupon.TitleAr.Contains(term)
                || x.Coupon.TitleEn.Contains(term));
        }

        // The order the home screen will use first, so the list reads the way the section will.
        var ordered = query.OrderBy(x => x.Offer.SortOrder).ThenByDescending(x => x.Offer.CreatedAt);
        var total = await ordered.CountAsync(ct);
        var rows = await ordered.Skip(page.Skip).Take(page.PageSize).ToListAsync(ct);

        var clinicIds = rows.Where(r => r.Offer.ClinicId is not null).Select(r => r.Offer.ClinicId!.Value).Distinct().ToList();
        var clinics = await db.Clinics.AsNoTracking()
            .Where(c => clinicIds.Contains(c.Id))
            .Select(c => new { c.Id, c.NameAr, c.NameEn, c.Slug })
            .ToDictionaryAsync(c => c.Id, ct);
        var reaches = await PlatformReachAsync(rows.Where(r => r.Coupon.ClinicId is null).Select(r => r.Coupon.Id), ct);

        var items = rows.Select(r =>
        {
            var clinic = r.Offer.ClinicId is { } id && clinics.TryGetValue(id, out var found) ? found : null;
            var coupon = r.Coupon;
            return new HomeOfferRowDto(
                r.Offer.Id,
                coupon.Id,
                clinic?.Id,
                clinic?.NameAr,
                clinic?.NameEn,
                clinic?.Slug,
                coupon.Code,
                coupon.TitleAr,
                coupon.TitleEn,
                coupon.DiscountType,
                coupon.Value,
                coupon.MaxDiscountEgp,
                coupon.ValidFrom,
                coupon.ValidTo,
                coupon.IsActive,
                r.Offer.State,
                r.Offer.SortOrder,
                r.Offer.StartsAt,
                r.Offer.EndsAt,
                r.Offer.BannerUrl,
                r.Offer.CreatedAt,
                r.Offer.DecidedBy,
                r.Offer.DecidedAt,
                r.Offer.DecisionNote,
                r.Coupon.ClinicId is null,
                r.Coupon.ClinicId is null && r.Coupon.AppliesToAllClinics,
                r.Coupon.ClinicId is null ? reaches.GetValueOrDefault(r.Coupon.Id) : 0);
        }).ToList();

        return new PagedResult<HomeOfferRowDto>(items, page.Page, page.PageSize, total);
    }

    public Task<HomeOfferRowDto> ApproveAsync(Guid id, CancellationToken ct) => DecideAsync(id, HomeOfferState.Approved, null, "offer.approved", ct);

    /// <summary>
    /// Hiding an offer needs a reason: the clinic made the offer, and "why not" is the one thing it cannot work out itself.
    /// </summary>
    public Task<HomeOfferRowDto> HideAsync(Guid id, string? note, CancellationToken ct)
    {
        var reason = (note ?? "").Trim();
        new ValidationErrors()
            .Require(reason.Length is > 0 and <= 300, "note", "Say in a line why the offer is not going on the home screen.")
            .ThrowIfAny();
        return DecideAsync(id, HomeOfferState.Hidden, reason, "offer.hidden", ct);
    }

    private async Task<HomeOfferRowDto> DecideAsync(Guid id, HomeOfferState state, string? note, string action, CancellationToken ct)
    {
        var offer = await LoadAsync(id, tracking: true, ct);
        if (offer.State != state)
        {
            var from = offer.State;
            var actor = await ActorAsync(ct);
            // A first approval puts the offer at the end of the section: it has never had a position of its own, and a
            // new offer appearing above the ones the console already arranged would push them all down.
            var placedLast = state == HomeOfferState.Approved && offer.DecidedAt is null && offer.SortOrder == 0;
            if (placedLast)
            {
                offer.SortOrder = await NextSortOrderAsync(ct);
            }

            offer.State = state;
            offer.DecidedBy = actor;
            offer.DecidedAt = Now;
            // The reason belongs to a refusal: an approval clears the one from before.
            offer.DecisionNote = note;
            audit.Add(actor, action, offer.ClinicId, new
            {
                offerId = offer.Id,
                couponId = offer.CouponId,
                from = from.ToString(),
                to = state.ToString(),
                note,
                sortOrder = placedLast ? offer.SortOrder : (int?)null,
            });
            await db.SaveChangesAsync(ct);
        }

        return await RowAsync(id, ct);
    }

    public async Task<HomeOfferRowDto> SetOrderAsync(Guid id, int? sortOrder, CancellationToken ct)
    {
        var offer = await LoadAsync(id, tracking: true, ct);
        var target = sortOrder ?? await NextSortOrderAsync(ct);
        var errors = new ValidationErrors().Require(target >= 0, "sortOrder", "sortOrder must be zero or more.");
        errors.ThrowIfAny();

        if (offer.SortOrder != target)
        {
            var actor = await ActorAsync(ct);
            var from = offer.SortOrder;
            offer.SortOrder = target;
            audit.Add(actor, "offer.reordered", offer.ClinicId, new { offerId = offer.Id, couponId = offer.CouponId, from, to = target });
            await db.SaveChangesAsync(ct);
        }

        return await RowAsync(id, ct);
    }

    public async Task<HomeOfferRowDto> SetPeriodAsync(Guid id, HomeOfferPeriodDto request, CancellationToken ct)
    {
        var offer = await LoadAsync(id, tracking: true, ct);
        var errors = new ValidationErrors();
        if (request.StartsAt is { } starts && request.EndsAt is { } ends)
        {
            errors.Require(ends >= starts, "endsAt", "endsAt must not be before startsAt.");
        }

        errors.ThrowIfAny();

        var actor = await ActorAsync(ct);
        var fromStart = offer.StartsAt;
        var fromEnd = offer.EndsAt;
        offer.StartsAt = request.StartsAt;
        offer.EndsAt = request.EndsAt;
        audit.Add(actor, "offer.period", offer.ClinicId, new
        {
            offerId = offer.Id,
            couponId = offer.CouponId,
            from = new { startsAt = fromStart, endsAt = fromEnd },
            to = new { startsAt = offer.StartsAt, endsAt = offer.EndsAt },
        });
        await db.SaveChangesAsync(ct);
        return await RowAsync(id, ct);
    }

    /// <summary>A new offer goes to the end of the console's order unless the console places it.</summary>
    private async Task<int> NextSortOrderAsync(CancellationToken ct) =>
        (await db.HomeOffers.AsNoTracking().Select(o => (int?)o.SortOrder).MaxAsync(ct) ?? 0) + 10;

    private async Task<HomeOffer> LoadAsync(Guid id, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.HomeOffers : db.HomeOffers.AsNoTracking();
        return await query.FirstOrDefaultAsync(o => o.Id == id, ct) ?? throw ApiException.NotFound();
    }

    // How many clinics each platform coupon reaches; the console's row says it instead of naming one clinic.
    private async Task<Dictionary<Guid, int>> PlatformReachAsync(IEnumerable<Guid> couponIds, CancellationToken ct)
    {
        var ids = couponIds.Distinct().ToList();
        return ids.Count == 0
            ? []
            : await db.CouponClinics.AsNoTracking()
                .Where(c => ids.Contains(c.CouponId))
                .GroupBy(c => c.CouponId)
                .Select(g => new { CouponId = g.Key, Clinics = g.Count() })
                .ToDictionaryAsync(x => x.CouponId, x => x.Clinics, ct);
    }

    private async Task<HomeOfferRowDto> RowAsync(Guid id, CancellationToken ct)
    {
        var offer = await db.HomeOffers.AsNoTracking()
            .Join(db.Coupons.AsNoTracking(), o => o.CouponId, c => c.Id, (o, c) => new { Offer = o, Coupon = c })
            .FirstOrDefaultAsync(x => x.Offer.Id == id, ct) ?? throw ApiException.NotFound();
        var clinic = offer.Offer.ClinicId is { } clinicId
            ? await db.Clinics.AsNoTracking().Where(c => c.Id == clinicId).Select(c => new { c.Id, c.NameAr, c.NameEn, c.Slug }).FirstOrDefaultAsync(ct)
            : null;
        var coupon = offer.Coupon;
        var reaches = await PlatformReachAsync(coupon.ClinicId is null ? [coupon.Id] : [], ct);
        return new HomeOfferRowDto(
            offer.Offer.Id,
            coupon.Id,
            clinic?.Id,
            clinic?.NameAr,
            clinic?.NameEn,
            clinic?.Slug,
            coupon.Code,
            coupon.TitleAr,
            coupon.TitleEn,
            coupon.DiscountType,
            coupon.Value,
            coupon.MaxDiscountEgp,
            coupon.ValidFrom,
            coupon.ValidTo,
            coupon.IsActive,
            offer.Offer.State,
            offer.Offer.SortOrder,
            offer.Offer.StartsAt,
            offer.Offer.EndsAt,
            offer.Offer.BannerUrl,
            offer.Offer.CreatedAt,
            offer.Offer.DecidedBy,
            offer.Offer.DecidedAt,
            offer.Offer.DecisionNote,
            coupon.ClinicId is null,
            coupon.ClinicId is null && coupon.AppliesToAllClinics,
            coupon.ClinicId is null ? reaches.GetValueOrDefault(coupon.Id) : 0);
    }

    /// <summary>The console admin behind this call, as the audit trail names them: their email, never a bare id.</summary>
    private async Task<string> ActorAsync(CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == current.Id).Select(u => u.Email).FirstOrDefaultAsync(ct)
        ?? current.Id.ToString();
}

public static class HomeOfferEndpoints
{
    public static void MapOffers(this RouteGroupBuilder api)
    {
        var offers = api.MapGroup("offers").WithTags("Offers");

        // Every clinic's offer, whatever its state, newest decision first inside the home screen's own order.
        offers.MapGet("", (HomeOfferAdminService service, int? page, int? pageSize, string? state, string? q, CancellationToken ct) =>
        {
            HomeOfferState? wanted = null;
            if (!string.IsNullOrWhiteSpace(state))
            {
                if (!Enum.TryParse<HomeOfferState>(state, ignoreCase: true, out var parsed))
                {
                    throw ApiException.Validation("state", "state must be pending, approved or hidden.");
                }

                wanted = parsed;
            }

            return service.ListAsync(PageRequest.Create(page, pageSize), wanted, q, ct);
        });

        offers.MapPost("{id:guid}/approve", (Guid id, HomeOfferAdminService service, CancellationToken ct) =>
            service.ApproveAsync(id, ct));

        // Hiding asks for the reason the clinic will read; approving needs none.
        offers.MapPost("{id:guid}/hide", (Guid id, HomeOfferDecisionDto request, HomeOfferAdminService service, CancellationToken ct) =>
            service.HideAsync(id, request.Note, ct));

        // Without a sortOrder the offer moves to the end of the list, which is what "show this next" means.
        offers.MapPost("{id:guid}/order", (Guid id, HomeOfferOrderDto request, HomeOfferAdminService service, CancellationToken ct) =>
            service.SetOrderAsync(id, request.SortOrder, ct));

        // The display window only: the coupon keeps its own validity, so a period here never changes what the code is worth.
        offers.MapPut("{id:guid}/period", (Guid id, HomeOfferPeriodDto request, HomeOfferAdminService service, CancellationToken ct) =>
            service.SetPeriodAsync(id, request, ct));
    }
}
