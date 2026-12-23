using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Domain;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Subscriptions;

/// <summary>
/// A clinic's subscription as the console reads it: the plan the platform sold, what it costs and how often, when it
/// renews, and whether that day has arrived. <c>due</c> is a reading of the renewal date, never a stored state: nothing
/// in this feature changes a clinic's status or switches anything off.
/// </summary>
public sealed record ClinicSubscriptionDto(
    Guid Id,
    Guid ClinicId,
    string ClinicNameAr,
    string ClinicNameEn,
    string PlanName,
    decimal AmountEgp,
    string Period,
    DateOnly StartsOn,
    DateOnly RenewsOn,
    string Status,
    string? Note,
    bool Due,
    // The renewal day the daily check last flagged, or null when it has not been flagged for the current renewal.
    DateOnly? DueFlaggedOn,
    int PaymentsCount,
    decimal PaidEgp,
    DateTime UpdatedAt);

/// <summary>What the console sends to set a clinic's plan. A missing field keeps what the row already has.</summary>
public sealed record ClinicSubscriptionInputDto(
    string? PlanName,
    decimal? AmountEgp,
    string? Period,
    DateOnly? StartsOn,
    DateOnly? RenewsOn,
    string? Note,
    bool? Cancelled);

/// <summary>One payment the platform took for a clinic's subscription, with who recorded it.</summary>
public sealed record ClinicSubscriptionPaymentDto(
    Guid Id,
    Guid SubscriptionId,
    decimal AmountEgp,
    DateOnly PaidOn,
    string Method,
    string? Reference,
    string? Note,
    Guid RecordedByUserId,
    string RecordedBy,
    DateTime CreatedAt);

/// <summary>Money the platform took for a subscription, as the console records it.</summary>
public sealed record RecordSubscriptionPaymentDto(
    decimal? AmountEgp,
    DateOnly? PaidOn,
    string? Method,
    string? Reference,
    string? Note);

/// <summary>
/// The platform's billing record for its clinics (F12, Dec 22, 2026): the plan each clinic is on, when it renews, and the
/// payments taken for it, recorded by hand from the console. A payment moves the renewal one period forward from the day
/// it was already due, not from the day the money arrived, so a late payment never shortens the next period. Nothing here
/// suspends a clinic, messages one, or touches its switches: a lapsed subscription is a flag on this screen and nothing more.
/// </summary>
public sealed class ClinicSubscriptionService(MoonlightDbContext db, CurrentUser current, AuditLog audit, TimeProvider clock)
{
    public const decimal MaxAmountEgp = 1_000_000m;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<ClinicSubscriptionDto?> GetAsync(Guid clinicId, CancellationToken ct)
    {
        var clinic = await RequireClinicAsync(clinicId, ct);
        var subscription = await db.ClinicSubscriptions.AsNoTracking()
            .Include(s => s.Payments)
            .FirstOrDefaultAsync(s => s.ClinicId == clinicId, ct);
        return subscription is null ? null : ToDto(subscription, clinic, Today(clinic));
    }

    public async Task<ClinicSubscriptionDto> SetAsync(Guid clinicId, ClinicSubscriptionInputDto request, CancellationToken ct)
    {
        var clinic = await RequireClinicAsync(clinicId, ct);
        var subscription = await db.ClinicSubscriptions.Include(s => s.Payments).FirstOrDefaultAsync(s => s.ClinicId == clinicId, ct);
        var created = subscription is null;
        subscription ??= new ClinicSubscription
        {
            ClinicId = clinicId,
            PlanName = "",
            StartsOn = Today(clinic),
            RenewsOn = Today(clinic),
            CreatedAt = Now,
        };

        var before = created ? null : Snapshot(subscription);

        if (request.PlanName is not null)
        {
            var name = request.PlanName.Trim();
            if (name.Length == 0 || name.Length > 100)
            {
                throw ApiException.Validation("planName", "planName must be between 1 and 100 characters.");
            }

            subscription.PlanName = name;
        }
        else if (created)
        {
            throw ApiException.Validation("planName", "planName is required.");
        }

        if (request.AmountEgp is { } amount)
        {
            if (amount < 0 || amount > MaxAmountEgp)
            {
                throw ApiException.Validation("amountEgp", $"amountEgp must be between 0 and {MaxAmountEgp:0}.");
            }

            subscription.AmountEgp = amount;
        }

        if (request.Period is not null)
        {
            subscription.Period = ParsePeriod(request.Period);
        }

        if (request.StartsOn is { } startsOn)
        {
            subscription.StartsOn = startsOn;
        }

        if (request.RenewsOn is { } renewsOn)
        {
            subscription.RenewsOn = renewsOn;
        }
        else if (created)
        {
            subscription.RenewsOn = AddPeriod(subscription.StartsOn, subscription.Period);
        }

        if (request.Note is not null)
        {
            subscription.Note = Clean(request.Note, "note", 500);
        }

        if (request.Cancelled is { } cancelled)
        {
            subscription.Status = cancelled ? SubscriptionStatus.Cancelled : SubscriptionStatus.Active;
        }

        subscription.UpdatedAt = Now;
        if (created)
        {
            db.ClinicSubscriptions.Add(subscription);
        }

        audit.Add(await ActorAsync(ct), created ? "clinic-subscription.created" : "clinic-subscription.updated", clinicId, new
        {
            subscriptionId = subscription.Id,
            before,
            after = Snapshot(subscription),
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            // Two first PUTs for the same clinic raced and the unique index refused the second row. The caller has
            // nothing to correct, only to read again, so it is a 409 and not a 500 (Claude's review, Dec 23, 2026).
            throw new ApiException(ErrorCodes.SubscriptionExists);
        }

        return ToDto(subscription, clinic, Today(clinic));
    }

    public async Task<IReadOnlyList<ClinicSubscriptionPaymentDto>> PaymentsAsync(Guid clinicId, CancellationToken ct)
    {
        await RequireClinicAsync(clinicId, ct);
        var rows = await db.ClinicSubscriptionPayments.AsNoTracking()
            .Where(p => p.ClinicId == clinicId)
            .OrderByDescending(p => p.PaidOn).ThenByDescending(p => p.CreatedAt).ThenBy(p => p.Id)
            .ToListAsync(ct);
        var names = await RecorderNamesAsync(rows.Select(r => r.RecordedByUserId), ct);
        return rows.Select(p => ToDto(p, names.GetValueOrDefault(p.RecordedByUserId) ?? "")).ToList();
    }

    public async Task<ClinicSubscriptionDto> RecordPaymentAsync(Guid clinicId, RecordSubscriptionPaymentDto request, CancellationToken ct)
    {
        var clinic = await RequireClinicAsync(clinicId, ct);

        // Two payments at once must not both credit the same period: the row is locked until this write commits, so the
        // second request reads the renewal the first one wrote instead of the one it found (Claude's review, Dec 23, 2026).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var subscription = await db.ClinicSubscriptions
            .FromSqlRaw("SELECT * FROM clinic_subscriptions WHERE clinic_id = {0} FOR UPDATE", clinicId)
            .Include(s => s.Payments)
            .FirstOrDefaultAsync(ct)
            ?? throw ApiException.NotFound();

        // A cancelled subscription takes no money: it is not due anything, and recording a payment against it would move a
        // renewal nobody is waiting for.
        if (subscription.Status == SubscriptionStatus.Cancelled)
        {
            throw new ApiException(ErrorCodes.InvalidTransition);
        }

        if (request.AmountEgp is not { } amount || amount <= 0 || amount > MaxAmountEgp)
        {
            throw ApiException.Validation("amountEgp", $"amountEgp must be more than 0 and at most {MaxAmountEgp:0}.");
        }

        var method = ParseMethod(request.Method);
        var paidOn = request.PaidOn ?? Today(clinic);
        var reference = Clean(request.Reference, "reference", 100);
        var note = Clean(request.Note, "note", 500);

        var payment = new ClinicSubscriptionPayment
        {
            ClinicId = clinicId,
            SubscriptionId = subscription.Id,
            AmountEgp = amount,
            PaidOn = paidOn,
            Method = method,
            Reference = reference,
            Note = note,
            RecordedByUserId = current.Id,
            CreatedAt = Now,
        };
        db.ClinicSubscriptionPayments.Add(payment);

        // One period forward from the day that was already due, never from the day the money arrived.
        var from = subscription.RenewsOn;
        subscription.RenewsOn = AddPeriod(from, subscription.Period);
        subscription.UpdatedAt = Now;
        // The renewal moved, so the mark the daily check left belongs to the day that has now been paid for.
        subscription.DueFlaggedOn = null;
        subscription.DueFlaggedAt = null;

        audit.Add(await ActorAsync(ct), "clinic-subscription.payment-recorded", clinicId, new
        {
            subscriptionId = subscription.Id,
            paymentId = payment.Id,
            amountEgp = amount,
            method = method.ToString(),
            paidOn = paidOn.ToString("yyyy-MM-dd"),
            renewsFrom = from.ToString("yyyy-MM-dd"),
            renewsTo = subscription.RenewsOn.ToString("yyyy-MM-dd"),
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return ToDto(subscription, clinic, Today(clinic));
    }

    /// <summary>
    /// What the platform is owed now: the active subscriptions whose renewal day has arrived in the clinic's own timezone,
    /// oldest first. A clinic with no subscription is not due anything, and nothing here writes a status or a flag.
    /// </summary>
    public async Task<PagedResult<ClinicSubscriptionDto>> DueAsync(PageRequest page, CancellationToken ct)
    {
        var rows = await db.ClinicSubscriptions.AsNoTracking()
            .Include(s => s.Clinic)
            .Include(s => s.Payments)
            .Where(s => s.Status == SubscriptionStatus.Active)
            .ToListAsync(ct);

        var due = rows
            .Where(s => s.Clinic is not null && s.RenewsOn <= Today(s.Clinic))
            .Select(s => ToDto(s, s.Clinic!, Today(s.Clinic!)))
            .OrderBy(d => d.RenewsOn)
            .ThenBy(d => d.ClinicNameEn, StringComparer.Ordinal)
            .ToList();

        return new PagedResult<ClinicSubscriptionDto>(due.Skip(page.Skip).Take(page.PageSize).ToList(), page.Page, page.PageSize, due.Count);
    }

    private async Task<Clinic> RequireClinicAsync(Guid clinicId, CancellationToken ct) =>
        await db.Clinics.AsNoTracking().FirstOrDefaultAsync(c => c.Id == clinicId, ct) ?? throw ApiException.NotFound();

    // The clinic's own day, from the clock the rest of the console reads.
    private DateOnly Today(Clinic clinic) => ClinicTime.LocalDate(Now, ClinicTime.FindZone(clinic.Timezone));

    private static DateOnly AddPeriod(DateOnly day, SubscriptionPeriod period) =>
        period == SubscriptionPeriod.Yearly ? day.AddYears(1) : day.AddMonths(1);

    private static SubscriptionPeriod ParsePeriod(string value) => value.Trim().ToLowerInvariant() switch
    {
        "monthly" => SubscriptionPeriod.Monthly,
        "yearly" => SubscriptionPeriod.Yearly,
        _ => throw ApiException.Validation("period", "period must be monthly or yearly."),
    };

    private static SubscriptionPaymentMethod ParseMethod(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "cash" => SubscriptionPaymentMethod.Cash,
        "transfer" => SubscriptionPaymentMethod.Transfer,
        "instapay" => SubscriptionPaymentMethod.InstaPay,
        "wallet" => SubscriptionPaymentMethod.Wallet,
        _ => throw ApiException.Validation("method", "method must be cash, transfer, instapay or wallet."),
    };

    private static string? Clean(string? text, string field, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (trimmed.Length > max)
        {
            throw ApiException.Validation(field, $"{field} must be at most {max} characters.");
        }

        return trimmed;
    }

    private static object Snapshot(ClinicSubscription s) => new
    {
        planName = s.PlanName,
        amountEgp = s.AmountEgp,
        period = s.Period.ToString(),
        startsOn = s.StartsOn.ToString("yyyy-MM-dd"),
        renewsOn = s.RenewsOn.ToString("yyyy-MM-dd"),
        status = s.Status.ToString(),
    };

    private async Task<Dictionary<Guid, string>> RecorderNamesAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0)
        {
            return [];
        }

        return await db.Users.AsNoTracking()
            .Where(u => list.Contains(u.Id))
            .Select(u => new { u.Id, Name = u.FullName ?? u.Email ?? u.Phone })
            .ToDictionaryAsync(u => u.Id, u => u.Name, ct);
    }

    private async Task<string> ActorAsync(CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == current.Id).Select(u => u.Email).FirstOrDefaultAsync(ct)
        ?? current.Id.ToString();

    private static ClinicSubscriptionDto ToDto(ClinicSubscription s, Clinic clinic, DateOnly today) => new(
        s.Id,
        s.ClinicId,
        clinic.NameAr,
        clinic.NameEn,
        s.PlanName,
        s.AmountEgp,
        s.Period.ToString(),
        s.StartsOn,
        s.RenewsOn,
        s.Status.ToString(),
        s.Note,
        s.Status == SubscriptionStatus.Active && s.RenewsOn <= today,
        s.DueFlaggedOn == s.RenewsOn ? s.DueFlaggedOn : null,
        s.Payments.Count,
        s.Payments.Sum(p => p.AmountEgp),
        s.UpdatedAt);

    private static ClinicSubscriptionPaymentDto ToDto(ClinicSubscriptionPayment p, string recordedBy) => new(
        p.Id,
        p.SubscriptionId,
        p.AmountEgp,
        p.PaidOn,
        p.Method.ToString(),
        p.Reference,
        p.Note,
        p.RecordedByUserId,
        recordedBy,
        p.CreatedAt);
}

public static class ClinicSubscriptionEndpoints
{
    public static void MapClinicSubscriptions(this RouteGroupBuilder api)
    {
        var subscriptions = api.MapGroup("").WithTags("Subscriptions");

        // One clinic's plan and renewal. An empty answer means the clinic is on no plan yet: the console shows the form.
        subscriptions.MapGet("clinics/{clinicId:guid}/subscription", (Guid clinicId, ClinicSubscriptionService service, CancellationToken ct) =>
            service.GetAsync(clinicId, ct));

        subscriptions.MapPut("clinics/{clinicId:guid}/subscription", (Guid clinicId, ClinicSubscriptionInputDto request, ClinicSubscriptionService service, CancellationToken ct) =>
            service.SetAsync(clinicId, request, ct));

        subscriptions.MapGet("clinics/{clinicId:guid}/subscription/payments", (Guid clinicId, ClinicSubscriptionService service, CancellationToken ct) =>
            service.PaymentsAsync(clinicId, ct));

        subscriptions.MapPost("clinics/{clinicId:guid}/subscription/payments", (Guid clinicId, RecordSubscriptionPaymentDto request, ClinicSubscriptionService service, CancellationToken ct) =>
            service.RecordPaymentAsync(clinicId, request, ct));

        // What the platform is owed now, oldest renewal first.
        subscriptions.MapGet("subscriptions/due", (ClinicSubscriptionService service, int? page, int? pageSize, CancellationToken ct) =>
            service.DueAsync(PageRequest.Create(page, pageSize), ct));
    }
}
