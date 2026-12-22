using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Promotions;

/// <summary>One clinic a platform coupon was given to, as the console names it.</summary>
public sealed record PlatformCouponClinicDto(Guid Id, string NameAr, string NameEn, string Slug);

/// <summary>
/// A platform coupon as the console lists it. A platform coupon has no clinic of its own: it works at every clinic, or only
/// at the ones listed on it, and the platform carries the discount.
/// </summary>
public sealed record PlatformCouponDto(
    Guid Id,
    string Code,
    string TitleAr,
    string TitleEn,
    string? DescriptionAr,
    string? DescriptionEn,
    CouponDiscountType DiscountType,
    decimal Value,
    decimal? MaxDiscountEgp,
    DateOnly ValidFrom,
    DateOnly ValidTo,
    int? MaxRedemptions,
    int PerPatientLimit,
    bool IsActive,
    bool AppliesToAllClinics,
    string Funding,
    IReadOnlyList<PlatformCouponClinicDto> Clinics,
    int RedemptionsCount,
    DateTime CreatedAt,
    // The code is for a patient's first booking on the platform (Ahmed, Dec 22, 2026).
    bool FirstBookingOnly = false);

/// <summary>
/// What the console sends for a platform coupon. <c>appliesToAllClinics</c> false means the coupon works only at the clinics
/// in <c>clinicIds</c>, and then at least one clinic is required. <c>maxRedemptions</c> is the platform-wide cap.
/// </summary>
public sealed record PlatformCouponInputDto(
    string? Code,
    string? TitleAr,
    string? TitleEn,
    string? DescriptionAr,
    string? DescriptionEn,
    CouponDiscountType? DiscountType,
    decimal? Value,
    decimal? MaxDiscountEgp,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    int? MaxRedemptions,
    int? PerPatientLimit,
    bool? IsActive,
    bool? AppliesToAllClinics,
    IReadOnlyList<Guid>? ClinicIds,
    // Who carries the discount: clinic (the default) or platform. A platform coupon that the clinic funds is still a
    // platform code, but the discount comes out of the clinic's own money, so it stays behind the clinic's switch.
    string? Funding,
    // Only for a patient's first booking anywhere on the platform, family included (Ahmed, Dec 22, 2026).
    bool? FirstBookingOnly);

/// <summary>What a platform coupon cost the platform at one clinic inside the report's range.</summary>
public sealed record PlatformSettlementRowDto(
    Guid CouponId,
    string Code,
    string TitleAr,
    string TitleEn,
    Guid? ClinicId,
    string? ClinicNameAr,
    string? ClinicNameEn,
    int Redemptions,
    decimal DiscountEgp);

public sealed record PlatformSettlementDto(DateOnly From, DateOnly To, IReadOnlyList<PlatformSettlementRowDto> Rows, int Redemptions, decimal DiscountEgp);

/// <summary>
/// The console's platform coupons: the codes the platform itself pays for. A clinic's own coupons stay in the clinic's
/// dashboard; these work across clinics, and the discount they carry is the platform's, not the clinic's.
/// </summary>
public sealed partial class PlatformCouponAdminService(MoonlightDbContext db, CurrentUser current, AuditLog audit, TimeProvider clock)
{
    [GeneratedRegex("^[A-Z0-9-]{3,20}$")]
    private static partial Regex CodePattern();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private static string Normalize(string? code) => (code ?? "").Trim().ToUpperInvariant();

    public async Task<PagedResult<PlatformCouponDto>> ListAsync(PageRequest page, string? search, bool? active, CancellationToken ct)
    {
        var query = db.Coupons.AsNoTracking().Where(c => c.ClinicId == null);
        if (active is { } wanted)
        {
            query = query.Where(c => c.IsActive == wanted);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var upper = Normalize(term);
            query = query.Where(c => c.Code.Contains(upper) || c.TitleAr.Contains(term) || c.TitleEn.Contains(term));
        }

        var ordered = query.OrderByDescending(c => c.CreatedAt).ThenBy(c => c.Id);
        var total = await ordered.CountAsync(ct);
        var rows = await ordered.Skip(page.Skip).Take(page.PageSize).Include(c => c.Clinics).ToListAsync(ct);
        var clinics = await ClinicNamesAsync(rows.SelectMany(r => r.Clinics).Select(c => c.ClinicId), ct);
        return new PagedResult<PlatformCouponDto>(rows.Select(c => ToDto(c, clinics)).ToList(), page.Page, page.PageSize, total);
    }

    public async Task<PlatformCouponDto> GetAsync(Guid id, CancellationToken ct)
    {
        var coupon = await LoadAsync(id, tracking: false, ct);
        var clinics = await ClinicNamesAsync(coupon.Clinics.Select(c => c.ClinicId), ct);
        return ToDto(coupon, clinics);
    }

    public async Task<PlatformCouponDto> CreateAsync(PlatformCouponInputDto request, CancellationToken ct)
    {
        var (type, clinicIds, funding) = await ValidateAsync(request, null, ct);
        var coupon = new Coupon
        {
            ClinicId = null,
            Code = Normalize(request.Code),
            TitleAr = request.TitleAr!.Trim(),
            TitleEn = request.TitleEn!.Trim(),
            DescriptionAr = Clean(request.DescriptionAr),
            DescriptionEn = Clean(request.DescriptionEn),
            DiscountType = type,
            Value = request.Value!.Value,
            MaxDiscountEgp = request.MaxDiscountEgp,
            ValidFrom = request.ValidFrom!.Value,
            ValidTo = request.ValidTo!.Value,
            MaxRedemptions = request.MaxRedemptions,
            PerPatientLimit = request.PerPatientLimit ?? 1,
            IsActive = request.IsActive ?? true,
            // A platform coupon is public by definition: it is a campaign the platform runs, not a code kept inside a clinic.
            IsPublic = true,
            AppliesToAllClinics = request.AppliesToAllClinics ?? true,
            Funding = funding,
            FirstBookingOnly = request.FirstBookingOnly ?? false,
            CreatedAt = Now,
        };
        coupon.Clinics = clinicIds.Select(id => new CouponClinic { CouponId = coupon.Id, ClinicId = id }).ToList();
        db.Coupons.Add(coupon);
        // The platform's campaign is a card on the home screen like a clinic's, and the console decides when it shows: it
        // starts pending, with no clinic of its own.
        db.HomeOffers.Add(new HomeOffer
        {
            CouponId = coupon.Id,
            ClinicId = null,
            State = HomeOfferState.Pending,
            CreatedAt = Now,
        });
        audit.Add(await ActorAsync(ct), "platform-coupon.created", null, new { couponId = coupon.Id, coupon.Code });
        await SaveAsync(ct);
        var clinics = await ClinicNamesAsync(coupon.Clinics.Select(c => c.ClinicId), ct);
        return ToDto(coupon, clinics);
    }

    public async Task<PlatformCouponDto> UpdateAsync(Guid id, PlatformCouponInputDto request, CancellationToken ct)
    {
        var (type, clinicIds, funding) = await ValidateAsync(request, id, ct);
        var coupon = await LoadAsync(id, tracking: true, ct);
        var code = Normalize(request.Code);
        var before = new { coupon.Code, coupon.Value, coupon.DiscountType, coupon.IsActive, coupon.AppliesToAllClinics };
        coupon.Code = code;
        coupon.TitleAr = request.TitleAr!.Trim();
        coupon.TitleEn = request.TitleEn!.Trim();
        coupon.DescriptionAr = Clean(request.DescriptionAr);
        coupon.DescriptionEn = Clean(request.DescriptionEn);
        coupon.DiscountType = type;
        coupon.Value = request.Value!.Value;
        coupon.MaxDiscountEgp = request.MaxDiscountEgp;
        coupon.ValidFrom = request.ValidFrom!.Value;
        coupon.ValidTo = request.ValidTo!.Value;
        coupon.MaxRedemptions = request.MaxRedemptions;
        coupon.PerPatientLimit = request.PerPatientLimit ?? 1;
        coupon.IsActive = request.IsActive ?? true;
        coupon.AppliesToAllClinics = request.AppliesToAllClinics ?? true;
        coupon.Funding = funding;
        // Not sent means unchanged, not off: a console build that predates the field must not switch the rule off.
        coupon.FirstBookingOnly = request.FirstBookingOnly ?? coupon.FirstBookingOnly;
        // The coupon keeps the redemptions it already had, so the clinic list is replaced rather than the row recreated.
        var existing = await db.CouponClinics.Where(c => c.CouponId == id).ToListAsync(ct);
        db.CouponClinics.RemoveRange(existing.Where(c => !clinicIds.Contains(c.ClinicId)));
        db.CouponClinics.AddRange(clinicIds.Where(c => existing.All(e => e.ClinicId != c))
            .Select(c => new CouponClinic { CouponId = id, ClinicId = c }));
        audit.Add(await ActorAsync(ct), "platform-coupon.updated", null, new
        {
            couponId = id,
            from = before,
            to = new { coupon.Code, coupon.Value, coupon.DiscountType, coupon.IsActive, coupon.AppliesToAllClinics },
            clinics = clinicIds,
        });
        await SaveAsync(ct);
        var clinics = await ClinicNamesAsync(clinicIds, ct);
        return ToDto(coupon, clinics);
    }

    /// <summary>
    /// What the platform owes the clinics for its own coupons in a date range: only platform-funded uses, grouped by coupon
    /// and clinic, because that money is the platform's to settle and a clinic's own coupons are not.
    /// </summary>
    public async Task<PlatformSettlementDto> SettlementAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var errors = new ValidationErrors().Require(to >= from, "to", "to must not be before from.");
        errors.ThrowIfAny();
        // The range is clinic-local days, the way every other date in this API is read.
        var zone = ClinicTime.FindZone(Clinic.DefaultTimezone);
        var fromUtc = ClinicTime.StartOfDayUtc(from, zone);
        var toUtc = ClinicTime.StartOfDayUtc(to.AddDays(1), zone);
        // The platform pays for visits that happened: a booking that is still coming, cancelled or a no-show is not on the
        // bill, and the day a use falls on is the day the visit was completed, not the day it was booked.
        var rows = await db.CouponRedemptions.AsNoTracking()
            .Join(db.Coupons.AsNoTracking().Where(c => c.ClinicId == null), r => r.CouponId, c => c.Id, (r, c) => new { Redemption = r, Coupon = c })
            .Join(db.Appointments.AsNoTracking(), x => x.Redemption.AppointmentId, a => a.Id, (x, a) => new { x.Redemption, x.Coupon, a.ClinicId, a.Status, a.CompletedAt })
            .Where(x => x.Status == AppointmentStatus.Completed && x.CompletedAt >= fromUtc && x.CompletedAt < toUtc)
            .GroupBy(x => new { x.Coupon.Id, x.Coupon.Code, x.Coupon.TitleAr, x.Coupon.TitleEn, x.ClinicId })
            .Select(g => new
            {
                g.Key.Id,
                g.Key.Code,
                g.Key.TitleAr,
                g.Key.TitleEn,
                g.Key.ClinicId,
                Redemptions = g.Count(),
                DiscountEgp = g.Sum(x => x.Redemption.DiscountEgp),
            })
            .OrderByDescending(x => x.DiscountEgp)
            .ToListAsync(ct);
        var clinics = await ClinicNamesAsync(rows.Select(r => r.ClinicId), ct);
        var items = rows.Select(r =>
        {
            var clinic = clinics.GetValueOrDefault(r.ClinicId);
            return new PlatformSettlementRowDto(r.Id, r.Code, r.TitleAr, r.TitleEn, r.ClinicId, clinic?.NameAr, clinic?.NameEn, r.Redemptions, r.DiscountEgp);
        }).ToList();
        return new PlatformSettlementDto(from, to, items, items.Sum(i => i.Redemptions), items.Sum(i => i.DiscountEgp));
    }

    private async Task<(CouponDiscountType Type, List<Guid> Clinics, CouponFunding Funding)> ValidateAsync(PlatformCouponInputDto request, Guid? excludeId, CancellationToken ct)
    {
        var code = Normalize(request.Code);
        // The platform runs the code; who pays for the discount is a separate, explicit choice that defaults to the clinic.
        var funding = string.IsNullOrWhiteSpace(request.Funding)
            ? CouponFunding.Clinic
            : Enum.TryParse<CouponFunding>(request.Funding, ignoreCase: true, out var parsedFunding) ? parsedFunding : (CouponFunding?)null;
        // A code is one code across the platform: taking one a clinic already uses, or one another platform coupon uses,
        // is a conflict the console has to resolve, not a field to fix.
        var taken = await db.Coupons.AsNoTracking()
            .AnyAsync(c => c.Code == code && (excludeId == null || c.Id != excludeId), ct);
        if (taken)
        {
            // The console puts the reason under the field that carries it, so the conflict names the field as well as its
            // own code: a bare 409 left the supervisor with a generic toast and no idea which box to change.
            throw new ApiException(ErrorCodes.CouponCodeTaken, errors: new Dictionary<string, string[]>
            {
                ["code"] = ["This code is already in use."],
            });
        }

        var errors = new ValidationErrors()
            .Require(CodePattern().IsMatch(code), "code", "code must be 3-20 characters: letters A-Z, digits and hyphens.")
            .RequireText(request.TitleAr, "titleAr", 200)
            .RequireText(request.TitleEn, "titleEn", 200)
            .RequireText(request.DescriptionAr, "descriptionAr", 1000, required: false)
            .RequireText(request.DescriptionEn, "descriptionEn", 1000, required: false)
            .Require(request.DiscountType is not null, "discountType", "discountType must be Percent or Fixed.")
            .Require(funding is not null, "funding", "funding must be Clinic or Platform.")
            .Require(request.Value is > 0 and <= 1_000_000, "value", "value must be greater than zero.")
            .Require(request.ValidFrom is not null, "validFrom", "validFrom is required.")
            .Require(request.ValidTo is not null, "validTo", "validTo is required.")
            .Require(request.MaxDiscountEgp is null or > 0, "maxDiscountEgp", "maxDiscountEgp must be greater than zero.")
            .Require(request.MaxRedemptions is null or > 0, "maxRedemptions", "maxRedemptions must be greater than zero.")
            .Require(request.PerPatientLimit is null or > 0, "perPatientLimit", "perPatientLimit must be at least 1.");
        if (request.DiscountType == CouponDiscountType.Percent)
        {
            errors.Require(request.Value is <= 100, "value", "A percent discount is at most 100.");
        }

        if (request.ValidFrom is { } from && request.ValidTo is { } to)
        {
            errors.Require(to >= from, "validTo", "validTo must not be before validFrom.");
        }

        var clinicIds = (request.ClinicIds ?? []).Distinct().ToList();
        var allClinics = request.AppliesToAllClinics ?? true;
        // A coupon for every clinic needs no list, and one that is not for every clinic needs at least one clinic.
        if (!allClinics)
        {
            errors.Require(clinicIds.Count > 0, "clinicIds", "Pick at least one clinic, or make the coupon work at every clinic.");
        }

        errors.ThrowIfAny();

        if (!allClinics)
        {
            var found = await db.Clinics.AsNoTracking().CountAsync(c => clinicIds.Contains(c.Id), ct);
            if (found != clinicIds.Count)
            {
                throw ApiException.Validation("clinicIds", "One of the clinics does not exist.");
            }
        }

        return (request.DiscountType!.Value, allClinics ? [] : clinicIds, funding!.Value);
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private async Task<Coupon> LoadAsync(Guid id, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.Coupons : db.Coupons.AsNoTracking();
        return await query.Include(c => c.Clinics).FirstOrDefaultAsync(c => c.Id == id && c.ClinicId == null, ct) ?? throw ApiException.NotFound();
    }

    private async Task<Dictionary<Guid, PlatformCouponClinicDto>> ClinicNamesAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        return await db.Clinics.AsNoTracking()
            .Where(c => list.Contains(c.Id))
            .Select(c => new PlatformCouponClinicDto(c.Id, c.NameAr, c.NameEn, c.Slug))
            .ToDictionaryAsync(c => c.Id, ct);
    }

    private static PlatformCouponDto ToDto(Coupon c, Dictionary<Guid, PlatformCouponClinicDto> clinics) => new(
        c.Id,
        c.Code,
        c.TitleAr,
        c.TitleEn,
        c.DescriptionAr,
        c.DescriptionEn,
        c.DiscountType,
        c.Value,
        c.MaxDiscountEgp,
        c.ValidFrom,
        c.ValidTo,
        c.MaxRedemptions,
        c.PerPatientLimit,
        c.IsActive,
        c.AppliesToAllClinics,
        c.Funding.ToString(),
        c.Clinics.Select(x => clinics.GetValueOrDefault(x.ClinicId))
            .Where(x => x is not null)
            .Select(x => x!)
            .OrderBy(x => x.NameEn)
            .ToList(),
        c.RedemptionsCount,
        c.CreatedAt,
        c.FirstBookingOnly);

    private async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            throw ApiException.Validation("code", "This code is already in use.");
        }
    }

    private async Task<string> ActorAsync(CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == current.Id).Select(u => u.Email).FirstOrDefaultAsync(ct)
        ?? current.Id.ToString();
}

public static class PlatformCouponEndpoints
{
    public static void MapPlatformCoupons(this RouteGroupBuilder api)
    {
        var coupons = api.MapGroup("platform-coupons").WithTags("PlatformCoupons");

        // Every platform coupon, newest first.
        coupons.MapGet("", (PlatformCouponAdminService service, int? page, int? pageSize, string? q, bool? active, CancellationToken ct) =>
            service.ListAsync(PageRequest.Create(page, pageSize), q, active, ct));

        coupons.MapGet("{id:guid}", (Guid id, PlatformCouponAdminService service, CancellationToken ct) =>
            service.GetAsync(id, ct));

        coupons.MapPost("", (PlatformCouponInputDto request, PlatformCouponAdminService service, CancellationToken ct) =>
            service.CreateAsync(request, ct));

        coupons.MapPut("{id:guid}", (Guid id, PlatformCouponInputDto request, PlatformCouponAdminService service, CancellationToken ct) =>
            service.UpdateAsync(id, request, ct));

        // The platform's own bill: platform-funded redemptions only, by coupon and clinic, over clinic-local days.
        coupons.MapGet("settlement", ([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, PlatformCouponAdminService service, CancellationToken ct) =>
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            return service.SettlementAsync(from ?? today.AddDays(-30), to ?? today, ct);
        });
    }
}
