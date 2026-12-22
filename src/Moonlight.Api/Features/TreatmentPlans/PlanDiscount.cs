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

/// <summary>A discount on a plan: a percentage of the plan's total and the reason for it. Both are required.</summary>
public sealed record SetPlanDiscountDto(decimal? Percent, string? Reason);

/// <summary>Clearing a discount may carry a reason; it is written to the audit row when it does.</summary>
public sealed record ClearPlanDiscountDto(string? Reason);

/// <summary>The clinic's cap on plan discounts, and the platform's ceiling above it.</summary>
public sealed record PlanDiscountCapDto(decimal MaxPercent, decimal PlatformMaxPercent);

public sealed record UpdatePlanDiscountCapDto(decimal? MaxPercent);

/// <summary>
/// The clinic admin's discount on a treatment plan (F8, Dec 22, 2026). The discount is a percentage of the plan's total,
/// capped by the clinic's own limit (20 until the admin changes it) and by the platform's 50. It comes off the unpaid
/// installments, the last one first, so paid money never moves; an installment is never driven below what is paid on it.
/// What the discount could not take from an installment comes off the part of the plan nobody scheduled yet, so the
/// plan's total, its installments and what is left always agree. One discount per plan: setting it again replaces it,
/// clearing it gives back exactly what it took. Every change is written down with its reason.
/// </summary>
public sealed class PlanDiscountService(MoonlightDbContext db, DashboardScope scope, CurrentUser current, TimeProvider clock)
{
    private const string PlanEntity = "treatmentPlan";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<PlanDiscountCapDto> GetCapAsync(CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        var clinic = await scope.RequireClinicAsync(ct);
        return new PlanDiscountCapDto(clinic.MaxPlanDiscountPercent, TreatmentPlan.PlatformMaxDiscountPercent);
    }

    public async Task<PlanDiscountCapDto> UpdateCapAsync(UpdatePlanDiscountCapDto request, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        new ValidationErrors()
            .Require(request.MaxPercent is { } max && max >= 0 && max <= TreatmentPlan.PlatformMaxDiscountPercent, "maxPercent",
                $"maxPercent must be between 0 and {TreatmentPlan.PlatformMaxDiscountPercent:0}.")
            .ThrowIfAny();

        var clinic = await scope.RequireClinicAsync(ct);
        var before = clinic.MaxPlanDiscountPercent;
        clinic.MaxPlanDiscountPercent = Math.Round(request.MaxPercent!.Value, 2, MidpointRounding.AwayFromZero);

        // A save that changes nothing writes nothing, the same rule the other clinic settings follow.
        if (before != clinic.MaxPlanDiscountPercent)
        {
            db.ClinicAuditLog.Add(ClinicAudit.Record(
                clinic.Id, current.Id, ClinicAudit.ClinicEntity, clinic.Id, ClinicAudit.PlanDiscountCapChangedAction, Now,
                new { maxPercent = before },
                new { maxPercent = clinic.MaxPlanDiscountPercent }));
            await db.SaveChangesAsync(ct);
        }

        return new PlanDiscountCapDto(clinic.MaxPlanDiscountPercent, TreatmentPlan.PlatformMaxDiscountPercent);
    }

    public async Task<PlanMoneyDto> SetAsync(Guid planId, SetPlanDiscountDto request, CancellationToken ct)
    {
        // The plan row is held from here to the commit, the same lock a payment takes, so a payment cannot land between
        // the read of what is unpaid and the write of the discount.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(planId, ct);
        // The plan is looked up before the role is asked, so another clinic's plan is a 404 for everybody and only the
        // people of this clinic reach the 403 (the rule every route of the dashboard follows).
        var plan = await LoadAsync(planId, ct);
        await scope.RequireClinicAdminAsync(ct);
        var reason = ValidateReason(request.Reason, required: true);
        var clinic = await scope.RequireClinicAsync(ct);
        var cap = Math.Min(clinic.MaxPlanDiscountPercent, TreatmentPlan.PlatformMaxDiscountPercent);
        var percent = request.Percent is { } typed ? Math.Round(typed, 2, MidpointRounding.AwayFromZero) : 0m;
        new ValidationErrors()
            .Require(percent > 0 && percent <= TreatmentPlan.PlatformMaxDiscountPercent, "percent",
                $"percent must be more than 0 and at most {TreatmentPlan.PlatformMaxDiscountPercent:0}.")
            .Require(percent <= cap, "percent", $"percent can be at most {cap:0.##} at this clinic.")
            .ThrowIfAny();

        if (plan.Status is TreatmentPlanStatus.Completed or TreatmentPlanStatus.Cancelled)
        {
            throw new ApiException(ErrorCodes.PlanNotDiscountable);
        }

        var before = plan.DiscountEgp > 0 ? DiscountOf(plan) : null;

        // One discount per plan: a second one replaces the first, so the first is given back before the new one is taken.
        GiveBack(plan);

        var gross = plan.GrossTotalEgp();
        var paid = plan.Installments.Sum(PlanInstallmentService.PaidOf);
        var unpaid = Math.Round(gross - paid, 2, MidpointRounding.AwayFromZero);
        if (unpaid <= 0)
        {
            throw new ApiException(ErrorCodes.PlanNotDiscountable);
        }

        var amount = Math.Round(gross * percent / 100m, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0)
        {
            throw ApiException.Validation("percent", "The discount comes to nothing on this plan. Choose a larger percentage.");
        }

        if (amount > unpaid)
        {
            throw new ApiException(ErrorCodes.DiscountExceedsRemaining);
        }

        var now = Now;
        TakeOff(plan, gross, amount, now);
        plan.DiscountPercent = percent;
        plan.DiscountEgp = amount;
        plan.DiscountReason = reason;
        plan.DiscountByUserId = current.Id;
        plan.DiscountAt = now;
        plan.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(plan.ClinicId, current.Id, PlanEntity, plan.Id,
            before is null ? "discount.applied" : "discount.changed", now, before, DiscountOf(plan), reason));
        LogAccess(plan, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return PlanInstallmentService.ToDto(plan);
    }

    public async Task<PlanMoneyDto> ClearAsync(Guid planId, ClearPlanDiscountDto? request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(planId, ct);
        var plan = await LoadAsync(planId, ct);
        await scope.RequireClinicAdminAsync(ct);
        var reason = ValidateReason(request?.Reason, required: false);
        if (plan.Status is TreatmentPlanStatus.Completed or TreatmentPlanStatus.Cancelled)
        {
            throw new ApiException(ErrorCodes.PlanNotDiscountable);
        }

        if (plan.DiscountEgp <= 0)
        {
            // Nothing to clear: the answer is the plan as it stands, and nothing is written.
            return PlanInstallmentService.ToDto(plan);
        }

        var now = Now;
        var before = DiscountOf(plan);
        GiveBack(plan);
        plan.DiscountPercent = null;
        plan.DiscountEgp = 0m;
        plan.DiscountReason = null;
        plan.DiscountByUserId = null;
        plan.DiscountAt = null;
        plan.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(plan.ClinicId, current.Id, PlanEntity, plan.Id, "discount.cleared", now, before, null, reason));
        LogAccess(plan, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return PlanInstallmentService.ToDto(plan);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    // Gives back to every installment exactly what the discount took from it.
    private void GiveBack(TreatmentPlan plan)
    {
        var now = Now;
        foreach (var installment in plan.Installments.Where(i => i.DiscountEgp > 0))
        {
            installment.AmountEgp = Math.Round(installment.AmountEgp + installment.DiscountEgp, 2, MidpointRounding.AwayFromZero);
            installment.DiscountEgp = 0m;
            installment.UpdatedAt = now;
        }
    }

    // Takes the discount off the unpaid installments, the last one first. An installment never goes below what is paid on
    // it. Whatever is left comes off the part of the plan that is not scheduled yet.
    private void TakeOff(TreatmentPlan plan, decimal gross, decimal amount, DateTime now)
    {
        var scheduled = plan.Installments.Sum(i => i.AmountEgp);
        var left = amount;
        foreach (var installment in plan.Installments
            .OrderByDescending(i => i.DueOn).ThenByDescending(i => i.SortOrder).ThenByDescending(i => i.Id))
        {
            if (left <= 0)
            {
                break;
            }

            var room = Math.Max(0m, Math.Round(installment.AmountEgp - PlanInstallmentService.PaidOf(installment), 2, MidpointRounding.AwayFromZero));
            var take = Math.Min(room, left);
            if (take <= 0)
            {
                continue;
            }

            installment.AmountEgp = Math.Round(installment.AmountEgp - take, 2, MidpointRounding.AwayFromZero);
            installment.DiscountEgp = Math.Round(installment.DiscountEgp + take, 2, MidpointRounding.AwayFromZero);
            installment.UpdatedAt = now;
            left = Math.Round(left - take, 2, MidpointRounding.AwayFromZero);
        }

        var unscheduled = Math.Max(0m, Math.Round(gross - scheduled, 2, MidpointRounding.AwayFromZero));
        if (left > unscheduled)
        {
            // Cannot happen while the schedule stays within the plan, which every schedule change enforces; refused rather
            // than written, so a schedule that somehow asks for more than the plan is never made worse.
            throw new ApiException(ErrorCodes.DiscountExceedsRemaining);
        }
    }

    private static object DiscountOf(TreatmentPlan plan) => new
    {
        percent = plan.DiscountPercent,
        amountEgp = plan.DiscountEgp,
        totalEgp = plan.NetTotalEgp(),
        byUserId = plan.DiscountByUserId,
        at = plan.DiscountAt,
    };

    private static string? ValidateReason(string? reason, bool required)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        var errors = new ValidationErrors();
        if (required || text is not null)
        {
            errors.Require(text is { Length: >= TreatmentPlan.MinDiscountReasonLength and <= TreatmentPlan.MaxDiscountReasonLength }, "reason",
                $"reason is required, {TreatmentPlan.MinDiscountReasonLength} to {TreatmentPlan.MaxDiscountReasonLength} characters.");
        }

        errors.ThrowIfAny();
        return text;
    }

    // Locks in the order a desk payment does: the patient's row first, then the plan. A payment holds the patient's row
    // while it allocates to installments, so taking the plan alone would let one land between the read of what is paid
    // and the write of the discount. A plan of another clinic is a 404 before any lock is taken.
    private async Task LockAsync(Guid planId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var patientId = await db.TreatmentPlans.AsNoTracking()
            .Where(p => p.Id == planId && p.ClinicId == clinicId)
            .Select(p => (Guid?)p.PatientUserId)
            .FirstOrDefaultAsync(ct) ?? throw ApiException.NotFound();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM users WHERE id = {patientId} FOR UPDATE", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM treatment_plans WHERE id = {planId} FOR UPDATE", ct);
    }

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

    // A plan is part of the patient's medical record, so changing it is logged like the rest of the record.
    private void LogAccess(TreatmentPlan plan, DateTime now) =>
        db.MedicalRecordAccesses.Add(new MedicalRecordAccess
        {
            ClinicId = plan.ClinicId,
            PatientUserId = plan.PatientUserId,
            FamilyMemberId = plan.FamilyMemberId,
            Resource = MedicalRecordResource.TreatmentPlan,
            ResourceId = plan.Id,
            ActorUserId = current.Id,
            Action = MedicalRecordAction.Updated,
            CreatedAt = now,
        });
}

[ApiController]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.DentalPlans)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardPlanDiscountController(PlanDiscountService discounts) : ControllerBase
{
    /// <summary>The clinic's cap on plan discounts and the platform's ceiling. Clinic admin only.</summary>
    [HttpGet("api/v1/dashboard/settings/plan-discount")]
    [RequireFeature(FeatureKeys.TreatmentPlanDiscount)]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(PlanDiscountCapDto), StatusCodes.Status200OK)]
    public Task<PlanDiscountCapDto> GetCap(CancellationToken ct) => discounts.GetCapAsync(ct);

    /// <summary>Set the clinic's cap, 0 to 50 percent. Clinic admin only; a change leaves an audit row with both values.</summary>
    [HttpPut("api/v1/dashboard/settings/plan-discount")]
    [RequireFeature(FeatureKeys.TreatmentPlanDiscount)]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(PlanDiscountCapDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public Task<PlanDiscountCapDto> UpdateCap(UpdatePlanDiscountCapDto request, CancellationToken ct) => discounts.UpdateCapAsync(request, ct);

    /// <summary>
    /// Put a discount on a plan, or replace the one it has: a percentage up to the clinic's cap, with a reason. It comes
    /// off the unpaid installments, last first. Clinic admin only.
    /// </summary>
    [HttpPost("api/v1/dashboard/treatment-plans/{id:guid}/discount")]
    [RequireFeature(FeatureKeys.TreatmentPlanDiscount)]
    [ProducesResponseType(typeof(PlanMoneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<PlanMoneyDto> Set(Guid id, SetPlanDiscountDto request, CancellationToken ct) => discounts.SetAsync(id, request, ct);

    /// <summary>Clear a plan's discount and give back exactly what it took. Clinic admin only.</summary>
    [HttpDelete("api/v1/dashboard/treatment-plans/{id:guid}/discount")]
    [RequireFeature(FeatureKeys.TreatmentPlanDiscount)]
    [ProducesResponseType(typeof(PlanMoneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanMoneyDto> Clear(Guid id, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] ClearPlanDiscountDto? request, CancellationToken ct) =>
        discounts.ClearAsync(id, request, ct);
}
