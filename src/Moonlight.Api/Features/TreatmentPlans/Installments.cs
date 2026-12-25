using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.TreatmentPlans;

public sealed record PlanPaymentDto(
    Guid Id,
    decimal AmountEgp,
    PlanPaymentMethod Method,
    string? ReferenceNumber,
    DateOnly PaidOn,
    string? Note,
    PlanPaymentStatus Status,
    Guid RecordedByUserId,
    DateTime CreatedAt,
    DateTime? CancelledAt,
    Guid? CancelledByUserId,
    string? CancelReason);

public sealed record PlanInstallmentDto(
    Guid Id,
    int SortOrder,
    decimal AmountEgp,
    DateOnly DueOn,
    string? Note,
    decimal PaidEgp,
    decimal RemainingEgp,
    IReadOnlyList<PlanPaymentDto> Payments,
    // How much of this installment the plan's discount took off; the amount above is already net of it.
    decimal DiscountEgp = 0m);

/// <summary>A plan's money as the payments screen reads it: what the plan totals, what the schedule asks for, and what is paid.</summary>
public sealed record PlanMoneyDto(
    Guid PlanId,
    decimal TotalEgp,
    decimal ScheduledEgp,
    decimal PaidEgp,
    decimal RemainingEgp,
    IReadOnlyList<PlanInstallmentDto> Installments,
    // TotalEgp is net of the plan's discount; these say what the quote was and what came off it.
    decimal GrossTotalEgp = 0m,
    decimal DiscountEgp = 0m,
    decimal? DiscountPercent = null);

public sealed record InstallmentInputDto(decimal? AmountEgp, DateOnly? DueOn, string? Note);

public sealed record InstallmentScheduleDto(IReadOnlyList<InstallmentInputDto>? Installments);

/// <summary>Split what is left of a plan into equal installments, starting on a day, one every so many days.</summary>
public sealed record InstallmentSplitDto(int? Count, DateOnly? FirstDueOn, int? EveryDays);

public sealed record PaymentInputDto(decimal? AmountEgp, PlanPaymentMethod? Method, string? ReferenceNumber, DateOnly? PaidOn, string? Note);

/// <summary>A payment cancelled by the clinic admin: the reason is part of the record, and the row stays.</summary>
public sealed record CancelPaymentDto(string? Reason);

/// <summary>
/// The installments that pay for a treatment plan: what is due when, what has been paid against each one, and what is
/// left. Money is recorded at the desk, against a named installment, so a balance is always explained by its rows
/// (Ahmed, Dec 19, 2026: no online collection, the patient pays in the clinic).
/// </summary>
public sealed class PlanInstallmentService(MoonlightDbContext db, CurrentUser current, DashboardScope scope, TimeProvider clock)
{
    private const string PlanEntity = "treatmentPlan";
    private const string InstallmentEntity = "treatmentPlanInstallment";
    private const string PaymentEntity = "treatmentPlanPayment";
    private const int MaxInstallments = 60;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<PlanMoneyDto> GetAsync(Guid planId, CancellationToken ct)
    {
        var plan = await LoadAsync(planId, ct);
        return ToDto(plan);
    }

    /// <summary>What a patient still owes across every plan the clinic holds for them, for the payments screen.</summary>
    public async Task<List<PlanMoneyDto>> ForPatientAsync(Guid userId, Guid? familyMemberId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        if (!await scope.Appointments().AnyAsync(a => a.PatientUserId == userId, ct))
        {
            throw ApiException.NotFound();
        }

        var plans = await db.TreatmentPlans.AsNoTracking()
            .Where(p => p.ClinicId == clinicId && p.PatientUserId == userId && p.FamilyMemberId == familyMemberId
                && p.Status != TreatmentPlanStatus.Cancelled)
            .Include(p => p.Stages).ThenInclude(s => s.Items)
            .Include(p => p.Installments).ThenInclude(i => i.Payments)
            .Include(p => p.Installments).ThenInclude(i => i.Allocations).ThenInclude(a => a.Payment)
            .OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id)
            .ToListAsync(ct);
        return plans.Select(ToDto).ToList();
    }

    public async Task<PlanMoneyDto> AddAsync(Guid planId, InstallmentScheduleDto request, CancellationToken ct)
    {
        var plan = await LoadForScheduleAsync(planId, ct);
        RequireOpen(plan);
        var inputs = request.Installments ?? [];
        if (inputs.Count == 0)
        {
            throw ApiException.Validation("installments", "Add at least one installment.");
        }

        var now = Now;
        // A row with no date of its own is due on the clinic's day, not UTC's: between the clinic's midnight and UTC's
        // the UTC day is still yesterday, and a row dated yesterday reads as already due (B25).
        var clinicToday = await ClinicTodayAsync(ct);
        var nextOrder = plan.Installments.Count == 0 ? 0 : plan.Installments.Max(i => i.SortOrder) + 1;
        foreach (var input in inputs)
        {
            var installment = Build(plan, input, nextOrder++, now, clinicToday);
            plan.Installments.Add(installment);
            db.TreatmentPlanInstallments.Add(installment);
        }

        RequireWithinPlan(plan, adding: 0m);
        Touch(plan, now, InstallmentEntity, "scheduleChanged", plan.Id);
        await db.SaveChangesAsync(ct);
        return ToDto(plan);
    }

    public async Task<PlanMoneyDto> UpdateAsync(Guid planId, Guid installmentId, InstallmentInputDto request, CancellationToken ct)
    {
        var plan = await LoadForScheduleAsync(planId, ct);
        RequireOpen(plan);
        var installment = plan.Installments.FirstOrDefault(i => i.Id == installmentId) ?? throw ApiException.NotFound();
        if (installment.Payments.Count > 0 && request.AmountEgp is { } smaller && smaller < PaidOf(installment))
        {
            throw ApiException.Unprocessable("amountEgp",
                "The amount cannot be less than what was already paid on this installment.",
                "لا يمكن أن يقل المبلغ عما دُفع بالفعل من هذا القسط.");
        }

        var before = AmountsOf(plan);
        var amount = ValidateAmount(request.AmountEgp, required: false) ?? installment.AmountEgp;
        var dueOn = request.DueOn ?? installment.DueOn;
        RequireDate(dueOn);
        installment.AmountEgp = amount;
        installment.DueOn = dueOn;
        installment.Note = Clean(request.Note) ?? installment.Note;
        installment.UpdatedAt = Now;
        RequireWithinPlan(plan, adding: 0m);
        Touch(plan, Now, InstallmentEntity, "updated", installment.Id, before);
        await db.SaveChangesAsync(ct);
        return ToDto(plan);
    }

    public async Task<PlanMoneyDto> DeleteAsync(Guid planId, Guid installmentId, CancellationToken ct)
    {
        // The check and the delete share one transaction holding the plan row, the same lock a payment takes when it is
        // recorded, so a payment cannot land between the check and the delete.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockPlanAsync(planId, ct);
        var plan = await LoadForScheduleAsync(planId, ct);
        RequireOpen(plan);
        var installment = plan.Installments.FirstOrDefault(i => i.Id == installmentId) ?? throw ApiException.NotFound();
        // Any payment row on the installment, whatever its state: a cancelled payment is still a row the clinic keeps, and
        // the cascade would delete it with the installment. A recorded payment is cancelled, never deleted
        // (Ahmed, Dec 22, 2026).
        if (await db.TreatmentPlanPayments.AnyAsync(p => p.InstallmentId == installmentId, ct))
        {
            throw new ApiException(ErrorCodes.InstallmentHasPayments);
        }
        // A desk payment can also be allocated to this installment: that allocation is money the clinic took, and the
        // cascade would take it with the installment (Ahmed, Dec 22, 2026).
        if (await db.PaymentAllocations.AnyAsync(a => a.InstallmentId == installmentId, ct))
        {
            throw new ApiException(ErrorCodes.InstallmentHasAllocations);
        }

        plan.Installments.Remove(installment);
        db.TreatmentPlanInstallments.Remove(installment);
        Touch(plan, Now, InstallmentEntity, "deleted", installment.Id);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsForeignKeyViolation(DbErrors.AllocationInstallmentConstraint))
        {
            // A payment allocated to this installment landed between the check and the delete. The database refuses the
            // delete, and the caller gets the same 409 the check would have given instead of a 500 (Claude, on #282).
            throw new ApiException(ErrorCodes.InstallmentHasAllocations);
        }

        await tx.CommitAsync(ct);
        return ToDto(plan);
    }

    /// <summary>Divides what is not yet scheduled into equal installments; the last one carries the rounding.</summary>
    public async Task<PlanMoneyDto> SplitAsync(Guid planId, InstallmentSplitDto request, CancellationToken ct)
    {
        var plan = await LoadForScheduleAsync(planId, ct);
        RequireOpen(plan);
        var count = request.Count ?? 0;
        if (count is < 1 or > MaxInstallments)
        {
            throw ApiException.Validation("count", $"count must be between 1 and {MaxInstallments}.");
        }

        var everyDays = request.EveryDays ?? 30;
        if (everyDays is < 1 or > 365)
        {
            throw ApiException.Validation("everyDays", "everyDays must be between 1 and 365.");
        }

        // Same rule as an added installment: no date of its own means the clinic's day, not UTC's (B25).
        var firstDueOn = request.FirstDueOn ?? await ClinicTodayAsync(ct);
        RequireDate(firstDueOn);

        var scheduled = plan.Installments.Sum(i => i.AmountEgp);
        var left = Math.Round(TotalOf(plan) - scheduled, 2, MidpointRounding.AwayFromZero);
        if (left <= 0)
        {
            throw ApiException.Unprocessable("count", "Every part of this plan is already scheduled.", "كل مبلغ هذه الخطة مقسّط بالفعل.");
        }

        var each = Math.Round(left / count, 2, MidpointRounding.AwayFromZero);
        var now = Now;
        var nextOrder = plan.Installments.Count == 0 ? 0 : plan.Installments.Max(i => i.SortOrder) + 1;
        var remaining = left;
        for (var index = 0; index < count; index++)
        {
            // The last installment takes whatever the rounding left over, so the schedule adds up to the plan exactly.
            var amount = index == count - 1 ? remaining : each;
            remaining = Math.Round(remaining - amount, 2, MidpointRounding.AwayFromZero);
            var installment = new TreatmentPlanInstallment
            {
                ClinicId = plan.ClinicId,
                PlanId = plan.Id,
                SortOrder = nextOrder++,
                AmountEgp = amount,
                DueOn = firstDueOn.AddDays(index * everyDays),
                CreatedAt = now,
                UpdatedAt = now,
            };
            plan.Installments.Add(installment);
            db.TreatmentPlanInstallments.Add(installment);
        }

        Touch(plan, now, InstallmentEntity, "scheduleChanged", plan.Id);
        await db.SaveChangesAsync(ct);
        return ToDto(plan);
    }

    public async Task<PlanMoneyDto> PayAsync(Guid planId, Guid installmentId, PaymentInputDto request, CancellationToken ct)
    {
        // Two desks taking money against the same installment at the same moment must not both read the same "left".
        // One transaction holds the plan row from the lock to the commit, so the second request waits and then reads
        // what the first one wrote; a lock outside a transaction is released the moment the statement ends and
        // protects nothing (Ahmed, Dec 19, 2026).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockPlanAsync(planId, ct);
        var plan = await LoadAsync(planId, ct);
        RequireOpen(plan);
        // D8: a draft takes no payment. The cash close counts it but the patient's balance does not (that counts active
        // and completed plans), so the money would be recorded in one place and missing from the other. Adding,
        // splitting and cancelling stay open on a draft, and a draft that already holds a payment stays usable.
        if (plan.Status == TreatmentPlanStatus.Draft)
        {
            throw new ApiException(ErrorCodes.PlanNotStarted);
        }

        var installment = plan.Installments.FirstOrDefault(i => i.Id == installmentId) ?? throw ApiException.NotFound();
        var amount = ValidateAmount(request.AmountEgp, required: true)!.Value;
        var remaining = Math.Round(installment.AmountEgp - PaidOf(installment), 2, MidpointRounding.AwayFromZero);
        if (amount > remaining)
        {
            throw ApiException.Unprocessable("amountEgp",
                $"This installment has {remaining:0.00} EGP left; record no more than that against it.",
                $"المتبقي على هذا القسط {remaining:0.00} جنيه، فلا يمكن تسجيل مبلغ أكبر منه.");
        }

        // The clinic's own day, not the server's: a payment taken at 23:30 UTC is already the next day in Cairo, and the
        // day's cash close counts the drawer by the clinic's day (Claude's review of F7.1, Dec 23, 2026).
        var paidOn = request.PaidOn ?? await ClinicTodayAsync(ct);
        RequireDate(paidOn);
        var method = request.Method ?? PlanPaymentMethod.Cash;
        var reference = Clean(request.ReferenceNumber);
        if (reference is { Length: > 100 })
        {
            throw ApiException.Validation("referenceNumber", "referenceNumber must be at most 100 characters.");
        }

        var now = Now;
        var payment = new TreatmentPlanPayment
        {
            ClinicId = plan.ClinicId,
            PlanId = plan.Id,
            InstallmentId = installment.Id,
            AmountEgp = amount,
            Method = method,
            ReferenceNumber = reference,
            PaidOn = paidOn,
            Note = Clean(request.Note),
            RecordedByUserId = current.Id,
            CreatedAt = now,
        };
        installment.Payments.Add(payment);
        db.TreatmentPlanPayments.Add(payment);
        installment.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(plan.ClinicId, current.Id, PaymentEntity, installment.Id, "recorded", now,
            after: new { installmentId = installment.Id, amountEgp = amount, method = method.ToString(), referenceNumber = reference, paidOn = paidOn.ToString("yyyy-MM-dd") }));
        Touch(plan, now, InstallmentEntity, "paid", installment.Id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDto(plan);
    }

    /// <summary>
    /// Cancels a recorded payment. Only the clinic admin may, and only with a reason: the row stays, marked cancelled, so
    /// the money's history is never rewritten and a cancelled payment stops counting as money in (Ahmed, Dec 19, 2026).
    /// </summary>
    public async Task<PlanMoneyDto> CancelPaymentAsync(Guid planId, Guid installmentId, Guid paymentId, CancelPaymentDto request, CancellationToken ct)
    {
        // The same hold as recording a payment: cancelling reads what is paid against the installment, so it takes the
        // plan row for the length of the transaction (Ahmed, Dec 19, 2026).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockPlanAsync(planId, ct);
        var plan = await LoadAsync(planId, ct);
        if (!await db.IsClinicAdminAsync(current.Id, plan.ClinicId, ct))
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        RequireOpen(plan);
        var installment = plan.Installments.FirstOrDefault(i => i.Id == installmentId) ?? throw ApiException.NotFound();
        var payment = installment.Payments.FirstOrDefault(p => p.Id == paymentId) ?? throw ApiException.NotFound();
        if (payment.Status == PlanPaymentStatus.Cancelled)
        {
            throw ApiException.Unprocessable("paymentId", "This payment is already cancelled.", "هذه الدفعة ملغاة بالفعل.");
        }

        var reason = Clean(request.Reason);
        if (reason is null)
        {
            throw ApiException.Validation("reason", "The reason is required.");
        }

        if (reason.Length > 500)
        {
            throw ApiException.Validation("reason", "The reason must be at most 500 characters.");
        }

        var now = Now;
        payment.Status = PlanPaymentStatus.Cancelled;
        payment.CancelledAt = now;
        payment.CancelledByUserId = current.Id;
        payment.CancelReason = reason;
        installment.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(plan.ClinicId, current.Id, PaymentEntity, installment.Id, "cancelled", now,
            before: new { installmentId = installment.Id, amountEgp = payment.AmountEgp, method = payment.Method.ToString() },
            reason: reason));
        Touch(plan, now, InstallmentEntity, "paymentCancelled", installment.Id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDto(plan);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private TreatmentPlanInstallment Build(TreatmentPlan plan, InstallmentInputDto input, int sortOrder, DateTime now, DateOnly clinicToday)
    {
        var amount = ValidateAmount(input.AmountEgp, required: true)!.Value;
        var dueOn = input.DueOn ?? clinicToday;
        RequireDate(dueOn);
        return new TreatmentPlanInstallment
        {
            ClinicId = plan.ClinicId,
            PlanId = plan.Id,
            SortOrder = sortOrder,
            AmountEgp = amount,
            DueOn = dueOn,
            Note = Clean(input.Note),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static decimal? ValidateAmount(decimal? amount, bool required)
    {
        if (amount is not { } value)
        {
            if (required)
            {
                throw ApiException.Validation("amountEgp", "The amount is required.");
            }

            return null;
        }

        if (value <= 0 || value > TreatmentPlanInstallment.MaxAmountEgp)
        {
            throw ApiException.Validation("amountEgp", "The amount must be more than zero and at most 1,000,000 EGP.");
        }

        return Math.Round(value, 2, MidpointRounding.AwayFromZero);
    }

    private static void RequireDate(DateOnly dueOn)
    {
        if (dueOn.Year is < 2000 or > 2100)
        {
            throw ApiException.Validation("dueOn", "The date must be a real calendar day.");
        }
    }

    // The schedule never asks the patient for more than the plan quotes.
    private static void RequireWithinPlan(TreatmentPlan plan, decimal adding)
    {
        var scheduled = plan.Installments.Sum(i => i.AmountEgp) + adding;
        var total = TotalOf(plan);
        if (scheduled > total)
        {
            throw ApiException.Unprocessable("amountEgp",
                $"The schedule would ask for {scheduled:0.00} EGP against a plan of {total:0.00} EGP.",
                $"مجموع الأقساط سيصبح {scheduled:0.00} جنيه، وهو أكبر من إجمالي الخطة {total:0.00} جنيه.");
        }
    }

    // The clinic's own date, the same one the desk payments and the cash close use.
    private async Task<DateOnly> ClinicTodayAsync(CancellationToken ct)
    {
        var clinic = await scope.RequireClinicAsync(ct);
        return ClinicTime.LocalDate(Now, ClinicTime.FindZone(clinic.Timezone));
    }

    private static void RequireOpen(TreatmentPlan plan)
    {
        if (plan.Status is TreatmentPlanStatus.Completed or TreatmentPlanStatus.Cancelled)
        {
            throw new ApiException(ErrorCodes.InvalidTransition);
        }
    }

    /// <summary>The plan's money as any of the clinic's people read it: the desk records payments too.</summary>
    // The row lock that makes the money serial: every path that reads what is left of an installment takes it first.
    private Task LockPlanAsync(Guid planId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM treatment_plans WHERE id = {planId} FOR UPDATE", ct);

    private async Task<TreatmentPlan> LoadAsync(Guid planId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var plan = await db.TreatmentPlans
            .Include(p => p.Stages).ThenInclude(s => s.Items)
            .Include(p => p.Installments).ThenInclude(i => i.Payments)
            .Include(p => p.Installments).ThenInclude(i => i.Allocations).ThenInclude(a => a.Payment)
            .FirstOrDefaultAsync(p => p.Id == planId && p.ClinicId == clinicId, ct) ?? throw ApiException.NotFound();
        if (!await scope.Appointments().AnyAsync(a => a.PatientUserId == plan.PatientUserId, ct))
        {
            throw ApiException.NotFound();
        }

        return plan;
    }

    /// <summary>Laying out the schedule is the doctor's or the clinic admin's work; the desk records the money only.</summary>
    private async Task<TreatmentPlan> LoadForScheduleAsync(Guid planId, CancellationToken ct)
    {
        // The role question comes first: the desk is refused outright, and another clinic's plan stays a 404 for the
        // people who may lay a schedule out.
        if (!scope.IsDoctor && !await db.IsClinicAdminAsync(current.Id, scope.ClinicId, ct))
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        return await LoadAsync(planId, ct);
    }

    private void Touch(TreatmentPlan plan, DateTime now, string entity, string action, Guid targetId, object? before = null)
    {
        plan.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(plan.ClinicId, current.Id, entity, targetId, action, now, before, new { planId = plan.Id, id = targetId }));
    }

    // What the patient owes for the plan: the lines minus the admin's discount, so the schedule never asks for more than that.
    private static decimal TotalOf(TreatmentPlan plan) => plan.NetTotalEgp();

    /// <summary>
    /// What has been paid against an installment: the plan payments recorded on it, plus the parts of desk payments the
    /// clinic put against it. A cancelled plan payment and a refunded desk payment are money that came and went, so
    /// neither counts.
    /// </summary>
    internal static decimal PaidOf(TreatmentPlanInstallment installment) =>
        Math.Round(
            installment.Payments.Where(p => p.Status == PlanPaymentStatus.Recorded).Sum(p => p.AmountEgp)
            + installment.Allocations.Where(a => a.Payment!.Status is PaymentStatus.Paid or PaymentStatus.Refunding).Sum(a => a.AmountEgp),
            2,
            MidpointRounding.AwayFromZero);

    private static object AmountsOf(TreatmentPlan plan) => new { scheduledEgp = plan.Installments.Sum(i => i.AmountEgp) };

    internal static PlanMoneyDto ToDto(TreatmentPlan plan)
    {
        var total = TotalOf(plan);
        var installments = plan.Installments
            .OrderBy(i => i.DueOn).ThenBy(i => i.SortOrder).ThenBy(i => i.Id)
            .Select(i => new PlanInstallmentDto(
                i.Id,
                i.SortOrder,
                i.AmountEgp,
                i.DueOn,
                i.Note,
                PaidOf(i),
                Math.Round(i.AmountEgp - PaidOf(i), 2, MidpointRounding.AwayFromZero),
                i.Payments.OrderBy(p => p.PaidOn).ThenBy(p => p.CreatedAt)
                    .Select(p => new PlanPaymentDto(p.Id, p.AmountEgp, p.Method, p.ReferenceNumber, p.PaidOn, p.Note, p.Status,
                        p.RecordedByUserId, p.CreatedAt, p.CancelledAt, p.CancelledByUserId, p.CancelReason)).ToList(),
                i.DiscountEgp))
            .ToList();
        var paid = Math.Round(installments.Sum(i => i.PaidEgp), 2, MidpointRounding.AwayFromZero);
        return new PlanMoneyDto(
            plan.Id,
            total,
            Math.Round(installments.Sum(i => i.AmountEgp), 2, MidpointRounding.AwayFromZero),
            paid,
            Math.Round(total - paid, 2, MidpointRounding.AwayFromZero),
            installments,
            plan.GrossTotalEgp(),
            plan.DiscountEgp,
            plan.DiscountPercent);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

[ApiController]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.DentalInstallments)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardPlanInstallmentsController(PlanInstallmentService installments) : ControllerBase
{
    /// <summary>A plan's installments: what each one asks for, what was paid against it and what is left.</summary>
    [HttpGet("api/v1/dashboard/treatment-plans/{id:guid}/installments")]
    [ProducesResponseType(typeof(PlanMoneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanMoneyDto> Get(Guid id, CancellationToken ct) => installments.GetAsync(id, ct);

    /// <summary>Every plan of a patient with its money, for the payments screen.</summary>
    [HttpGet("api/v1/dashboard/patients/{userId:guid}/plan-balance")]
    [ProducesResponseType(typeof(List<PlanMoneyDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<List<PlanMoneyDto>> ForPatient(Guid userId, Guid? familyMemberId, CancellationToken ct) =>
        installments.ForPatientAsync(userId, familyMemberId, ct);

    /// <summary>Add one or more installments to a plan, each with an amount and a due date.</summary>
    [HttpPost("api/v1/dashboard/treatment-plans/{id:guid}/installments")]
    [ProducesResponseType(typeof(PlanMoneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public Task<PlanMoneyDto> Add(Guid id, InstallmentScheduleDto request, CancellationToken ct) => installments.AddAsync(id, request, ct);

    /// <summary>Split what is left of the plan into equal installments from a first due date.</summary>
    [HttpPost("api/v1/dashboard/treatment-plans/{id:guid}/installments/split")]
    [ProducesResponseType(typeof(PlanMoneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public Task<PlanMoneyDto> Split(Guid id, InstallmentSplitDto request, CancellationToken ct) => installments.SplitAsync(id, request, ct);

    /// <summary>Change one installment's amount, due date or note.</summary>
    [HttpPut("api/v1/dashboard/treatment-plans/{id:guid}/installments/{installmentId:guid}")]
    [ProducesResponseType(typeof(PlanMoneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public Task<PlanMoneyDto> Update(Guid id, Guid installmentId, InstallmentInputDto request, CancellationToken ct) =>
        installments.UpdateAsync(id, installmentId, request, ct);

    /// <summary>Remove an installment nothing was paid against.</summary>
    [HttpDelete("api/v1/dashboard/treatment-plans/{id:guid}/installments/{installmentId:guid}")]
    [ProducesResponseType(typeof(PlanMoneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public Task<PlanMoneyDto> Delete(Guid id, Guid installmentId, CancellationToken ct) => installments.DeleteAsync(id, installmentId, ct);

    /// <summary>Record money taken against one installment: cash, InstaPay or a wallet, an optional transfer number, and who took it.</summary>
    [HttpPost("api/v1/dashboard/treatment-plans/{id:guid}/installments/{installmentId:guid}/payments")]
    [ProducesResponseType(typeof(PlanMoneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public Task<PlanMoneyDto> Pay(Guid id, Guid installmentId, PaymentInputDto request, CancellationToken ct) =>
        installments.PayAsync(id, installmentId, request, ct);

    /// <summary>Cancel a recorded payment with a reason. Clinic admin only; the row stays, marked cancelled.</summary>
    [HttpPost("api/v1/dashboard/treatment-plans/{id:guid}/installments/{installmentId:guid}/payments/{paymentId:guid}/cancel")]
    [ProducesResponseType(typeof(PlanMoneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanMoneyDto> CancelPayment(Guid id, Guid installmentId, Guid paymentId, CancelPaymentDto request, CancellationToken ct) =>
        installments.CancelPaymentAsync(id, installmentId, paymentId, request, ct);
}
