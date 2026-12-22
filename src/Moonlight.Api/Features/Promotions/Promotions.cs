using System.Net.Mime;
using System.Text.RegularExpressions;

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

public static class CouponReasons
{
    public const string NotFound = "NotFound";
    public const string Expired = "Expired";
    public const string NotStarted = "NotStarted";
    public const string Exhausted = "Exhausted";
    public const string PerPatientLimit = "PerPatientLimit";
    public const string FirstBookingOnly = "FirstBookingOnly";
    public const string NotApplicable = "NotApplicable";
    public const string NoPrice = "NoPrice";
}

public sealed record ValidateCouponDto(string? Code, Guid? DoctorId, Guid? ServiceId);

// The amount a code is worth is the price by another name, so DiscountEgp and TotalEgp are both null while the clinic's
// prices are hidden (the doctor's own switch, the clinic's, or publicPrices off): the patient is told the code applied and
// nothing about what it is worth, like every other price he reads.
// Code is the same machine code the booking answers with (COUPON_INVALID, COUPON_EXPIRED, ...), so a client shows one
// sentence per failure instead of guessing from Reason; Reason stays for the finer detail.
public sealed record CouponValidationDto(bool Valid, decimal? DiscountEgp, decimal? TotalEgp, string? Reason, string? Code);

// A code belongs to one clinic, so the public list names the clinic it was made for: the app shows that name
// on the offer card and takes the patient into that clinic, where the code works.
public sealed record PromotionDto(
    string Code,
    string Title,
    string? Description,
    CouponDiscountType DiscountType,
    decimal Value,
    DateOnly ValidTo,
    Guid? DoctorId,
    Guid? ServiceId,
    Guid? ClinicId,
    string? ClinicName,
    string? ClinicSlug,
    // The offer's banner on the home screen, when the console has given it one. Null keeps the plain card.
    string? ImageUrl = null,
    // True when the platform runs the coupon rather than a clinic: the card names the platform and the clinics it reaches
    // instead of one clinic, and it takes the patient to the doctors search.
    bool PlatformOffer = false,
    bool AppliesToAllClinics = false,
    int ClinicCount = 0);

public sealed record CouponDto(
    Guid Id,
    Guid? ClinicId,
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
    Guid? DoctorId,
    Guid? ServiceId,
    bool IsPublic,
    bool IsActive,
    int RedemptionsCount,
    DateTime CreatedAt,
    bool FirstBookingOnly = false);

public sealed record CouponInputDto(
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
    Guid? DoctorId,
    Guid? ServiceId,
    bool? IsPublic,
    bool? IsActive,
    bool? FirstBookingOnly = null);

public sealed record CouponRedemptionDto(Guid AppointmentId, Guid PatientUserId, string? PatientName, decimal DiscountEgp, DateTime CreatedAt);

public sealed record CouponEvaluation(bool Valid, string? Reason, Coupon? Coupon, decimal Price, decimal DiscountEgp)
{
    public decimal Total => Math.Max(0, Price - DiscountEgp);
}

public sealed partial class CouponService(
    MoonlightDbContext db,
    CurrentUser current,
    DashboardScope scope,
    Language lang,
    FeatureService features,
    TimeProvider clock)
{
    [GeneratedRegex("^[A-Z0-9-]{3,20}$")]
    private static partial Regex CodePattern();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // The price a booking costs: the service price, else the doctor's consultation fee.
    public static decimal? PriceOf(Doctor doctor, Service? service) => service?.PriceEgp ?? doctor.ConsultationFeeEgp;

    public static string NormalizeCode(string? code) => (code ?? "").Trim().ToUpperInvariant();

    // ---- Patient ------------------------------------------------------------------------------------------------

    // The clinics an offer can be seen at: an active clinic, and nothing else. A clinic the platform has switched off is
    // not a clinic a patient can book at, so it is not one an offer reaches, and it is not counted as one either.
    private Task<List<Guid>> ActiveClinicIdsAsync(CancellationToken ct) =>
        db.Clinics.AsNoTracking().Where(c => c.IsActive).Select(c => c.Id).ToListAsync(ct);

    public async Task<List<PromotionDto>> PublicOffersAsync(CancellationToken ct)
    {
        var today = ClinicTime.LocalDate(Now, ClinicTime.FindZone(Clinic.DefaultTimezone));
        // The switch is per clinic, so only the offers of clinics that have promotions on are listed.
        var clinicIds = await ActiveClinicIdsAsync(ct);
        var enabled = clinicIds.Where(id => features.IsEnabled(FeatureKeys.Promotions, id)).ToList();
        // No clinic offers promotions, so the public list answers the deployment default (403 while the switch is off).
        if (enabled.Count == 0)
        {
            features.Require(FeatureKeys.Promotions);
        }

        var rows = await db.Coupons.AsNoTracking()
            .Where(c => c.ClinicId != null && enabled.Contains(c.ClinicId!.Value))
            .Where(c => c.IsPublic && c.IsActive && c.ValidFrom <= today && c.ValidTo >= today && (c.MaxRedemptions == null || c.RedemptionsCount < c.MaxRedemptions))
            .OrderBy(c => c.ValidTo).ThenBy(c => c.Code).ToListAsync(ct);
        var clinics = await db.Clinics.AsNoTracking()
            .Where(c => enabled.Contains(c.Id))
            .Select(c => new { c.Id, c.NameAr, c.NameEn, c.Slug })
            .ToDictionaryAsync(c => c.Id, ct);
        return rows.Select(c =>
        {
            var clinic = c.ClinicId is { } id && clinics.TryGetValue(id, out var found) ? found : null;
            return new PromotionDto(
                c.Code,
                lang.Pick(c.TitleAr, c.TitleEn),
                lang.PickOptional(c.DescriptionAr, c.DescriptionEn),
                c.DiscountType,
                c.Value,
                c.ValidTo,
                c.DoctorId,
                c.ServiceId,
                clinic?.Id,
                clinic is null ? null : lang.Pick(clinic.NameAr, clinic.NameEn),
                clinic?.Slug,
                ClinicCount: c.ClinicId is { } clinicId && enabled.Contains(clinicId) ? 1 : 0);
        }).ToList();
    }

    // How many clinics an offer really reaches. A clinic's own offer needs that clinic's switch on. A platform-funded
    // campaign does not depend on the switch at all, because the platform is paying for it, which is the rule booking
    // already follows; one the clinic funds stays behind the switch.
    private static int Reach(
        HomeOffer offer, Coupon coupon, Dictionary<Guid, (int All, int Taking)> reached, List<Guid> enabled, List<Guid> clinicIds)
    {
        if (offer.ClinicId is { } clinic)
        {
            return enabled.Contains(clinic) ? 1 : 0;
        }

        var paying = coupon.Funding == CouponFunding.Platform;
        if (coupon.AppliesToAllClinics)
        {
            return paying ? clinicIds.Count : enabled.Count;
        }

        var found = reached.GetValueOrDefault(coupon.Id);
        return paying ? found.All : found.Taking;
    }

    /// <summary>
    /// The home screen's offers: the console-approved placements, in the console's order, inside their display window.
    /// A coupon a clinic has published but the console has not approved yet is not here; it still works in booking.
    /// </summary>
    public async Task<List<PromotionDto>> HomeOffersAsync(CancellationToken ct)
    {
        var now = Now;
        var today = ClinicTime.LocalDate(now, ClinicTime.FindZone(Clinic.DefaultTimezone));
        var clinicIds = await ActiveClinicIdsAsync(ct);
        var enabled = clinicIds.Where(id => features.IsEnabled(FeatureKeys.Promotions, id)).ToList();

        var rows = await db.HomeOffers.AsNoTracking()
            .Where(o => o.State == HomeOfferState.Approved)
            .Where(o => o.StartsAt == null || o.StartsAt <= now)
            .Where(o => o.EndsAt == null || o.EndsAt >= now)
            .Join(db.Coupons.AsNoTracking(), o => o.CouponId, c => c.Id, (o, c) => new { Offer = o, Coupon = c })
            .Where(x => x.Coupon.IsPublic && x.Coupon.IsActive && x.Coupon.ValidFrom <= today && x.Coupon.ValidTo >= today)
            .Where(x => x.Coupon.MaxRedemptions == null || x.Coupon.RedemptionsCount < x.Coupon.MaxRedemptions)
            .ToListAsync(ct);

        // The clinics each platform coupon reaches, and how many of those take promotions; who pays decides which of the
        // two counts matters.
        var platformIds = rows.Where(x => x.Coupon.ClinicId is null).Select(x => x.Coupon.Id).Distinct().ToList();
        var reached = platformIds.Count == 0
            ? []
            : (await db.CouponClinics.AsNoTracking()
                    .Where(c => platformIds.Contains(c.CouponId))
                    // A campaign that names its clinics still reaches only the active ones, so a clinic the platform has
                    // switched off is not in the count even when the console named it.
                    .Where(c => clinicIds.Contains(c.ClinicId))
                    .Select(c => new { c.CouponId, c.ClinicId })
                    .ToListAsync(ct))
                .GroupBy(c => c.CouponId)
                .ToDictionary(g => g.Key, g => (All: g.Count(), Taking: g.Count(c => enabled.Contains(c.ClinicId))));

        var shown = rows
            .Select(x => new { x.Offer, x.Coupon, Reach = Reach(x.Offer, x.Coupon, reached, enabled, clinicIds) })
            .Where(x => x.Reach > 0)
            // The console's order first; two offers the console left on the same number fall to the newest.
            .OrderBy(x => x.Offer.SortOrder).ThenByDescending(x => x.Offer.CreatedAt).ThenBy(x => x.Coupon.Code)
            .ToList();

        // With no clinic taking promotions and nothing a platform campaign can still put there, the section is off and the
        // answer is the refusal it always was. A clinic that simply has no offers yet gets an empty list, not a refusal.
        if (shown.Count == 0 && enabled.Count == 0)
        {
            features.Require(FeatureKeys.Promotions);
        }

        var clinics = await db.Clinics.AsNoTracking()
            .Where(c => clinicIds.Contains(c.Id))
            .Select(c => new { c.Id, c.NameAr, c.NameEn, c.Slug })
            .ToDictionaryAsync(c => c.Id, ct);

        return shown.Select(x =>
        {
            var coupon = x.Coupon;
            var clinic = coupon.ClinicId is { } id && clinics.TryGetValue(id, out var found) ? found : null;
            var platform = coupon.ClinicId is null;
            var reaches = x.Reach;
            return new PromotionDto(
                coupon.Code,
                lang.Pick(coupon.TitleAr, coupon.TitleEn),
                lang.PickOptional(coupon.DescriptionAr, coupon.DescriptionEn),
                coupon.DiscountType,
                coupon.Value,
                coupon.ValidTo,
                coupon.DoctorId,
                coupon.ServiceId,
                clinic?.Id,
                clinic is null ? null : lang.Pick(clinic.NameAr, clinic.NameEn),
                clinic?.Slug,
                x.Offer.BannerUrl,
                platform,
                platform && coupon.AppliesToAllClinics,
                reaches);
        }).ToList();
    }

    public async Task<CouponValidationDto> ValidateAsync(ValidateCouponDto request, CancellationToken ct)
    {
        // Without a doctor there is no clinic to ask, so the deployment value answers first.
        if (request.DoctorId is null)
        {
            features.Require(FeatureKeys.Promotions);
        }

        // A code that no coupon can have is simply a wrong code: the patient typed or pasted something, and a field error
        // about the length of it tells them nothing they can act on. Every wrong code answers COUPON_INVALID instead.
        new ValidationErrors()
            .Require(!string.IsNullOrWhiteSpace(request.Code), "code", "code is required.")
            .Require(request.DoctorId is not null, "doctorId", "doctorId is required.")
            .ThrowIfAny();

        var doctor = await db.Doctors.AsNoTracking().Include(d => d.Clinic).FirstOrDefaultAsync(d => d.Id == request.DoctorId, ct) ?? throw ApiException.NotFound();
        var service = request.ServiceId is { } serviceId
            ? await db.Services.AsNoTracking().FirstOrDefaultAsync(s => s.Id == serviceId && s.DoctorId == doctor.Id && s.IsActive, ct)
              ?? throw ApiException.Validation("serviceId", "The service does not exist for this doctor.")
            : null;
        var evaluation = await EvaluateAsync(request.Code, doctor, service, current.Id, ct);
        // A clinic's promotions are behind its switch. A platform-funded coupon is the platform's own campaign and pays for
        // itself, so it works at that clinic anyway; a clinic-funded coupon there stays closed with the rest of its offers.
        if (evaluation.Coupon is null || evaluation.Coupon.Funding != CouponFunding.Platform)
        {
            features.Require(FeatureKeys.Promotions, doctor.ClinicId);
        }

        var pricesVisible = doctor.ShowPrices && doctor.Clinic!.ShowPrices && features.IsEnabled(FeatureKeys.PublicPrices, doctor.Clinic.Id);
        return new CouponValidationDto(
            evaluation.Valid,
            pricesVisible ? evaluation.DiscountEgp : null,
            pricesVisible ? evaluation.Total : null,
            evaluation.Reason,
            evaluation.Valid ? null : CodeFor(evaluation.Reason!));
    }

    /// <summary>Checks a coupon for one booking. The doctor must have its Clinic loaded.</summary>
    public async Task<CouponEvaluation> EvaluateAsync(string? code, Doctor doctor, Service? service, Guid patientUserId, CancellationToken ct)
    {
        var price = PriceOf(doctor, service) ?? 0m;
        var normalized = NormalizeCode(code);
        // A code is either a clinic's own coupon or a platform coupon that covers this clinic. When both carry the same
        // code the clinic's own wins: the clinic made it for its own patients, and two coupons never stack on one booking.
        var coupon = normalized.Length == 0
            ? null
            : await db.Coupons.AsNoTracking()
                .Include(c => c.Clinics)
                .Where(c => c.Code == normalized)
                .Where(c => c.ClinicId == doctor.ClinicId || c.ClinicId == null)
                .OrderByDescending(c => c.ClinicId != null)
                .FirstOrDefaultAsync(ct);
        if (coupon is null || !coupon.IsActive)
        {
            return Invalid(CouponReasons.NotFound, price);
        }

        // A platform coupon reaches the clinics it was given to: every clinic, or the ones listed on it.
        var reachesClinic = coupon.ClinicId is { } own
            ? own == doctor.ClinicId
            : coupon.AppliesToAllClinics || coupon.Clinics.Any(c => c.ClinicId == doctor.ClinicId);
        var applicable = reachesClinic
            && (coupon.DoctorId is null || coupon.DoctorId == doctor.Id)
            && (coupon.ServiceId is null || coupon.ServiceId == service?.Id);
        if (!applicable)
        {
            return Invalid(CouponReasons.NotApplicable, price);
        }

        var today = ClinicTime.LocalDate(Now, ClinicTime.FindZone(doctor.Clinic!.Timezone));
        if (today < coupon.ValidFrom)
        {
            return Invalid(CouponReasons.NotStarted, price);
        }

        if (today > coupon.ValidTo)
        {
            return Invalid(CouponReasons.Expired, price);
        }

        if (coupon.MaxRedemptions is { } max && coupon.RedemptionsCount >= max)
        {
            return Invalid(CouponReasons.Exhausted, price);
        }

        var used = await db.CouponRedemptions.CountAsync(r => r.CouponId == coupon.Id && r.PatientUserId == patientUserId, ct);
        if (used >= coupon.PerPatientLimit)
        {
            return Invalid(CouponReasons.PerPatientLimit, price);
        }

        // A first-booking code: the account has not booked yet that still stands. A clinic's code asks about that clinic, a
        // platform's about the whole platform (Ahmed, Dec 22, 2026).
        if (coupon.FirstBookingOnly && await HasBookedBeforeAsync(coupon, patientUserId, ct))
        {
            return Invalid(CouponReasons.FirstBookingOnly, price);
        }

        if (price <= 0)
        {
            return Invalid(CouponReasons.NoPrice, price);
        }

        return new CouponEvaluation(true, null, coupon, price, DiscountFor(coupon, price));
    }

    public static decimal DiscountFor(Coupon coupon, decimal price)
    {
        var discount = coupon.DiscountType == CouponDiscountType.Percent ? price * coupon.Value / 100m : coupon.Value;
        if (coupon.MaxDiscountEgp is { } cap)
        {
            discount = Math.Min(discount, cap);
        }

        return Math.Round(Math.Min(discount, price), 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Whether the account has a booking that still stands. A clinic coupon asks about its own clinic, a platform coupon
    /// about every clinic, and the account is the whole account: a booking made for a family member counts with it. A
    /// cancelled or rejected booking does not count, and neither does one the clinic never answered, which is cancelled
    /// too; an upcoming booking and a no-show do (Ahmed, Dec 22, 2026).
    /// </summary>
    private Task<bool> HasBookedBeforeAsync(Coupon coupon, Guid accountId, CancellationToken ct)
    {
        // The clinic filter sits on the appointments table, and a platform coupon's question is about every clinic, so the
        // filter is dropped here and the clinic is named only when the coupon belongs to one.
        var bookings = db.Appointments.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.PatientUserId == accountId && a.Status != AppointmentStatus.Cancelled);
        if (coupon.ClinicId is { } clinicId)
        {
            bookings = bookings.Where(a => a.ClinicId == clinicId);
        }

        return bookings.AnyAsync(ct);
    }

    // Used by booking inside its transaction: the conditional UPDATE keeps maxRedemptions exact under concurrency.
    public async Task RedeemAsync(Coupon coupon, Guid appointmentId, Guid patientUserId, decimal discountEgp, CancellationToken ct)
    {
        var updated = await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE coupons SET redemptions_count = redemptions_count + 1 WHERE id = {coupon.Id} AND (max_redemptions IS NULL OR redemptions_count < max_redemptions)", ct);
        if (updated == 0)
        {
            throw Invalid(CouponReasons.Exhausted);
        }

        // Re-count under the caller's patient lock: the check made while pricing the booking ran before the lock.
        var used = await db.CouponRedemptions.CountAsync(r => r.CouponId == coupon.Id && r.PatientUserId == patientUserId, ct);
        if (used >= coupon.PerPatientLimit)
        {
            throw Invalid(CouponReasons.PerPatientLimit);
        }

        // The same again for a first-booking code: two bookings of the same account at the same moment both read "no
        // booking yet" before the lock, and only one of them may pass (Ahmed, Dec 22, 2026).
        if (coupon.FirstBookingOnly && await HasBookedBeforeAsync(coupon, patientUserId, ct))
        {
            throw Invalid(CouponReasons.FirstBookingOnly);
        }

        db.CouponRedemptions.Add(new CouponRedemption
        {
            CouponId = coupon.Id,
            AppointmentId = appointmentId,
            PatientUserId = patientUserId,
            DiscountEgp = discountEgp,
            Funding = coupon.Funding,
            CreatedAt = Now,
        });
    }

    /// <summary>A cancelled appointment gives its coupon use back.</summary>
    public async Task ReleaseAsync(Guid appointmentId, CancellationToken ct)
    {
        var released = await db.CouponRedemptions.Where(r => r.AppointmentId == appointmentId).Select(r => r.CouponId).ToListAsync(ct);
        if (released.Count == 0)
        {
            return;
        }

        await db.CouponRedemptions.Where(r => r.AppointmentId == appointmentId).ExecuteDeleteAsync(ct);
        foreach (var couponId in released)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE coupons SET redemptions_count = GREATEST(redemptions_count - 1, 0) WHERE id = {couponId}", ct);
        }
    }

    public static ApiException Invalid(string reason) =>
        new(CodeFor(reason), extensions: new Dictionary<string, object?> { ["reason"] = reason });

    /// <summary>
    /// The code a coupon failure answers with. A patient can act on "this code is not valid", "it expired", "it has not
    /// started" and "it is used up" in different ways, so each of those is its own code; the rest stay COUPON_INVALID.
    /// </summary>
    public static string CodeFor(string reason) => reason switch
    {
        CouponReasons.Expired => ErrorCodes.CouponExpired,
        CouponReasons.NotStarted => ErrorCodes.CouponNotStarted,
        CouponReasons.Exhausted => ErrorCodes.CouponExhausted,
        CouponReasons.PerPatientLimit => ErrorCodes.CouponAlreadyUsed,
        CouponReasons.FirstBookingOnly => ErrorCodes.CouponFirstBookingOnly,
        _ => ErrorCodes.CouponInvalid,
    };

    private static CouponEvaluation Invalid(string reason, decimal price) => new(false, reason, null, price, 0);

    // ---- Dashboard ----------------------------------------------------------------------------------------------

    public async Task<List<CouponDto>> ListAsync(CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var rows = await db.Coupons.AsNoTracking().Where(c => c.ClinicId == clinicId).OrderByDescending(c => c.CreatedAt).ThenBy(c => c.Id).ToListAsync(ct);
        return rows.Select(ToDto).ToList();
    }

    public async Task<CouponDto> GetAsync(Guid id, CancellationToken ct) => ToDto(await LoadAsync(id, tracking: false, ct));

    public async Task<CouponDto> CreateAsync(CouponInputDto request, CancellationToken ct)
    {
        // A coupon is money off the clinic's prices: the admin's call, not every staff member's.
        await scope.RequireClinicAdminAsync(ct);
        var clinicId = scope.ClinicId;
        await ValidateAsync(request, clinicId, null, ct);
        var coupon = new Coupon
        {
            ClinicId = clinicId,
            Code = NormalizeCode(request.Code),
            TitleAr = "",
            TitleEn = "",
            CreatedAt = Now,
        };
        Apply(coupon, request);
        db.Coupons.Add(coupon);
        // The placement rides in the same save as the coupon: a public coupon can never end up without its row because a
        // second save failed.
        if (coupon.IsPublic)
        {
            db.HomeOffers.Add(PendingOffer(coupon));
        }

        await SaveAsync(ct);
        return ToDto(coupon);
    }

    public async Task<CouponDto> UpdateAsync(Guid id, CouponInputDto request, CancellationToken ct)
    {
        // A coupon is money off the clinic's prices: the admin's call, not every staff member's.
        await scope.RequireClinicAdminAsync(ct);
        var clinicId = scope.ClinicId;
        await ValidateAsync(request, clinicId, id, ct);
        var coupon = await LoadAsync(id, tracking: true, ct);
        var offer = await db.HomeOffers.FirstOrDefaultAsync(o => o.CouponId == coupon.Id, ct);
        // What the console approved is the offer a patient saw. Changing what it says, or what it is worth, sends it back
        // for approval; changing its dates, its cap or whether it is active does not.
        var contentChanged = coupon.TitleAr != request.TitleAr!.Trim()
            || coupon.TitleEn != request.TitleEn!.Trim()
            || coupon.DescriptionAr != (string.IsNullOrWhiteSpace(request.DescriptionAr) ? null : request.DescriptionAr.Trim())
            || coupon.DescriptionEn != (string.IsNullOrWhiteSpace(request.DescriptionEn) ? null : request.DescriptionEn.Trim())
            || coupon.DiscountType != request.DiscountType!.Value
            || coupon.Value != request.Value!.Value;
        coupon.Code = NormalizeCode(request.Code);
        Apply(coupon, request);
        if (offer is null)
        {
            if (coupon.IsPublic)
            {
                db.HomeOffers.Add(PendingOffer(coupon));
            }
        }
        else if (offer.State == HomeOfferState.Approved && contentChanged)
        {
            offer.State = HomeOfferState.Pending;
            offer.DecidedBy = null;
            offer.DecidedAt = null;
        }

        await SaveAsync(ct);
        return ToDto(coupon);
    }

    // A coupon that was redeemed keeps its history: it is deactivated instead of removed.
    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        // A coupon is money off the clinic's prices: the admin's call, not every staff member's.
        await scope.RequireClinicAdminAsync(ct);
        var coupon = await LoadAsync(id, tracking: true, ct);
        if (coupon.RedemptionsCount > 0 || await db.CouponRedemptions.AnyAsync(r => r.CouponId == id, ct))
        {
            coupon.IsActive = false;
        }
        else
        {
            db.Coupons.Remove(coupon);
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<List<CouponRedemptionDto>> RedemptionsAsync(Guid id, CancellationToken ct)
    {
        await LoadAsync(id, tracking: false, ct);
        var rows = await db.CouponRedemptions.AsNoTracking().Where(r => r.CouponId == id)
            .Join(db.Users, r => r.PatientUserId, u => u.Id, (r, u) => new { r, u.FullName })
            .OrderByDescending(x => x.r.CreatedAt).ToListAsync(ct);
        return rows.Select(x => new CouponRedemptionDto(x.r.AppointmentId, x.r.PatientUserId, x.FullName, x.r.DiscountEgp, x.r.CreatedAt)).ToList();
    }

    private async Task<Coupon> LoadAsync(Guid id, bool tracking, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var query = tracking ? db.Coupons : db.Coupons.AsNoTracking();
        return await query.FirstOrDefaultAsync(c => c.Id == id && c.ClinicId == clinicId, ct) ?? throw ApiException.NotFound();
    }

    private async Task ValidateAsync(CouponInputDto request, Guid clinicId, Guid? excludeId, CancellationToken ct)
    {
        var code = NormalizeCode(request.Code);
        var duplicate = await db.Coupons.AsNoTracking()
            .AnyAsync(c => c.ClinicId == clinicId && c.Code == code && (excludeId == null || c.Id != excludeId), ct);
        // A platform coupon owns its code across every clinic, so a clinic cannot take it: that is a conflict to resolve,
        // not a field to correct. The clinic scope's query filter hides coupons with no clinic, which is exactly the row
        // being looked for here, so the lookup reads past it.
        var platformOwned = await db.Coupons.AsNoTracking().IgnoreQueryFilters()
            .AnyAsync(c => c.ClinicId == null && c.Code == code && (excludeId == null || c.Id != excludeId), ct);
        if (platformOwned)
        {
            throw new ApiException(ErrorCodes.CouponCodeTaken);
        }

        var errors = new ValidationErrors()
            .Require(!duplicate, "code", "code is already used by another coupon in this clinic.")
            .Require(CodePattern().IsMatch(NormalizeCode(request.Code)), "code", "code must be 3-20 characters: letters A-Z, digits and hyphens.")
            .RequireText(request.TitleAr, "titleAr", 200)
            .RequireText(request.TitleEn, "titleEn", 200)
            .RequireText(request.DescriptionAr, "descriptionAr", 1000, required: false)
            .RequireText(request.DescriptionEn, "descriptionEn", 1000, required: false)
            .Require(request.DiscountType is not null, "discountType", "discountType must be Percent or Fixed.")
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

        errors.ThrowIfAny();

        if (request.DoctorId is { } doctorId && !await scope.Doctors().AnyAsync(d => d.Id == doctorId, ct))
        {
            throw ApiException.Validation("doctorId", "The doctor does not exist in this clinic.");
        }

        if (request.ServiceId is { } serviceId && !await db.Services.AnyAsync(s => s.Id == serviceId && db.Doctors.Any(d => d.Id == s.DoctorId && d.ClinicId == clinicId), ct))
        {
            throw ApiException.Validation("serviceId", "The service does not exist in this clinic.");
        }
    }

    private static void Apply(Coupon coupon, CouponInputDto request)
    {
        coupon.TitleAr = request.TitleAr!.Trim();
        coupon.TitleEn = request.TitleEn!.Trim();
        coupon.DescriptionAr = string.IsNullOrWhiteSpace(request.DescriptionAr) ? null : request.DescriptionAr.Trim();
        coupon.DescriptionEn = string.IsNullOrWhiteSpace(request.DescriptionEn) ? null : request.DescriptionEn.Trim();
        coupon.DiscountType = request.DiscountType!.Value;
        coupon.Value = request.Value!.Value;
        coupon.MaxDiscountEgp = request.MaxDiscountEgp;
        coupon.ValidFrom = request.ValidFrom!.Value;
        coupon.ValidTo = request.ValidTo!.Value;
        coupon.MaxRedemptions = request.MaxRedemptions;
        coupon.PerPatientLimit = request.PerPatientLimit ?? 1;
        coupon.DoctorId = request.DoctorId;
        coupon.ServiceId = request.ServiceId;
        coupon.IsPublic = request.IsPublic ?? false;
        coupon.IsActive = request.IsActive ?? true;
        // A client that does not send the field keeps whatever the coupon already says: the form predates it.
        coupon.FirstBookingOnly = request.FirstBookingOnly ?? coupon.FirstBookingOnly;
    }

    // A coupon a clinic publishes waits for the console's approval before it reaches the home screen; the coupon itself
    // works in booking straight away (Ahmed, Dec 17, 2026). Turning the public flag off leaves the row alone, and the home
    // list skips a coupon that is not public, so turning it back on cannot skip the approval it never got.
    private HomeOffer PendingOffer(Coupon coupon) => new()
    {
        CouponId = coupon.Id,
        ClinicId = coupon.ClinicId,
        State = HomeOfferState.Pending,
        CreatedAt = Now,
    };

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

    private static CouponDto ToDto(Coupon c) => new(
        c.Id, c.ClinicId, c.Code, c.TitleAr, c.TitleEn, c.DescriptionAr, c.DescriptionEn, c.DiscountType, c.Value, c.MaxDiscountEgp,
        c.ValidFrom, c.ValidTo, c.MaxRedemptions, c.PerPatientLimit, c.DoctorId, c.ServiceId, c.IsPublic, c.IsActive, c.RedemptionsCount, c.CreatedAt,
        c.FirstBookingOnly);
}

[ApiController]
[Authorize]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class PromotionsController(CouponService coupons) : ControllerBase
{
    /// <summary>Public, active offers (localized by Accept-Language). Needs sign-in when guestBrowsing is off.</summary>
    [HttpGet("api/v1/promotions")]
    [AllowAnonymous]
    [RequireSignInUnlessGuestBrowsing]
    [ProducesResponseType(typeof(List<PromotionDto>), StatusCodes.Status200OK)]
    public Task<List<PromotionDto>> Offers(CancellationToken ct) => coupons.PublicOffersAsync(ct);

    /// <summary>
    /// The home screen's offers: only the placements the console approved, inside their display window, in the console's
    /// order. A clinic's coupon that is waiting for approval is not here, but it still works in booking.
    /// </summary>
    [HttpGet("api/v1/promotions/home")]
    [AllowAnonymous]
    [RequireSignInUnlessGuestBrowsing]
    [ProducesResponseType(typeof(List<PromotionDto>), StatusCodes.Status200OK)]
    public Task<List<PromotionDto>> HomeOffers(CancellationToken ct) => coupons.HomeOffersAsync(ct);

    /// <summary>Check a coupon for a doctor/service without booking. Answers 200 with <c>valid=false</c> and a <c>reason</c> when it cannot be used.</summary>
    [HttpPost("api/v1/coupons/validate")]
    [Authorize(Roles = Roles.Patient)]
    [ProducesResponseType(typeof(CouponValidationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<CouponValidationDto> Validate(ValidateCouponDto request, CancellationToken ct) => coupons.ValidateAsync(request, ct);
}

[ApiController]
[Route("api/v1/dashboard/coupons")]
[Authorize(Policy = ClinicAdminOrStaffPolicy.Name)]
[RequireFeature(FeatureKeys.Promotions)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardCouponsController(CouponService coupons) : ControllerBase
{
    /// <summary>List the clinic's coupons, newest first.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<CouponDto>), StatusCodes.Status200OK)]
    public Task<List<CouponDto>> List(CancellationToken ct) => coupons.ListAsync(ct);

    /// <summary>One coupon.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(CouponDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<CouponDto> Get(Guid id, CancellationToken ct) => coupons.GetAsync(id, ct);

    /// <summary>Create a coupon (<c>validFrom</c>/<c>validTo</c> are clinic-local dates, both inclusive).</summary>
    [HttpPost]
    [ProducesResponseType(typeof(CouponDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create(CouponInputDto request, CancellationToken ct)
    {
        var created = await coupons.CreateAsync(request, ct);
        return Created($"/api/v1/dashboard/coupons/{created.Id}", created);
    }

    /// <summary>Replace a coupon (the redemption counter is kept).</summary>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(CouponDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<CouponDto> Update(Guid id, CouponInputDto request, CancellationToken ct) => coupons.UpdateAsync(id, request, ct);

    /// <summary>Delete a coupon; one that was redeemed is deactivated instead.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await coupons.DeleteAsync(id, ct);
        return NoContent();
    }

    /// <summary>Who redeemed the coupon and for which appointment.</summary>
    [HttpGet("{id:guid}/redemptions")]
    [ProducesResponseType(typeof(List<CouponRedemptionDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<List<CouponRedemptionDto>> Redemptions(Guid id, CancellationToken ct) => coupons.RedemptionsAsync(id, ct);
}
