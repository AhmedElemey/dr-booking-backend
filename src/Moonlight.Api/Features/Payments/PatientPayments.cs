using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Payments;

/// <summary>One part of a payment: what it was put against, and how much of it went there.</summary>
public sealed record PaymentAllocationDto(Guid? AppointmentId, Guid? InstallmentId, decimal AmountEgp);

/// <summary>The money the desk took and how it was split (Ahmed, Dec 19, 2026).</summary>
public sealed record PatientPaymentDto(
    Guid Id,
    Guid PatientUserId,
    decimal AmountEgp,
    decimal CreditEgp,
    PaymentMethod Method,
    IReadOnlyList<PaymentAllocationDto> Allocations);

/// <summary>
/// Money taken at the desk for a patient. <c>AppointmentId</c> or <c>InstallmentId</c> names the one thing reception chose
/// to pay first; without either the split runs oldest due first. Anything left over every charge stays as the patient's
/// credit.
/// </summary>
public sealed record RecordPatientPaymentDto(
    decimal? AmountEgp,
    PaymentMethod? Method,
    string? TransactionRef,
    Guid? AppointmentId,
    Guid? InstallmentId,
    string? Note);

/// <summary>
/// The desk takes one amount from a patient and the clinic puts it against what that patient owes, oldest first: a visit's
/// due date is its slot, an installment's is its due date, and the two are ordered together. Reception can name the visit
/// or the installment it is collecting for instead, and then the rest of the amount carries on oldest first. Whatever is
/// left after every charge is covered stays with the clinic as the patient's credit and is spent by the next charge, which
/// is why the balance goes below zero (Ahmed, Dec 19, 2026). The split is written down on the payment itself.
/// </summary>
public sealed class PatientPaymentService(
    MoonlightDbContext db,
    DashboardScope scope,
    CurrentUser current,
    TimeProvider clock)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<PatientPaymentDto> RecordAsync(Guid userId, RecordPatientPaymentDto request, CancellationToken ct)
    {
        var amount = request.AmountEgp ?? 0m;
        var errors = new ValidationErrors();
        errors.Require(amount > 0, "amountEgp", "amountEgp must be more than zero.");
        errors.Require(decimal.Round(amount, 2) == amount, "amountEgp", "amountEgp has at most two decimals.");
        var method = request.Method ?? PaymentMethod.Cash;
        // Online money arrives through the provider, never typed at the desk.
        errors.Require(method != PaymentMethod.Online, "method", "Online payments are not recorded at the desk.");
        // The transfer number the desk copies off a receipt is short; anything longer is not one.
        var reference = request.TransactionRef?.Trim();
        errors.Require(reference is null || reference.Length <= 60, "transactionRef", "transactionRef must be at most 60 characters.");
        errors.ThrowIfAny();

        // The cap is checked here, before the patient, the lock or any row: a bigger amount cannot be stored, and letting
        // it reach the database answered a plain typing mistake with a 500 (B26, Dec 24, 2026).
        if (amount > Payment.MaxAmountEgp)
        {
            throw new ApiException(
                ErrorCodes.PaymentAmountTooLarge,
                errors: new Dictionary<string, string[]> { ["amountEgp"] = ["amountEgp must be at most 1000000."] });
        }

        var clinicId = scope.ClinicId;
        if (!await scope.Appointments().AnyAsync(a => a.PatientUserId == userId, ct))
        {
            throw ApiException.NotFound();
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Two desks taking money for the same patient at the same moment must not both spend the same charge, so the
        // patient's row is locked for the length of this transaction and the second one waits its turn.
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM users WHERE id = {0} FOR UPDATE", [userId], ct);

        // A target that is not this patient's is not found, never silently treated as no target at all.
        if (request.AppointmentId is { } namedAppointment
            && !await scope.Appointments().AnyAsync(a => a.Id == namedAppointment && a.PatientUserId == userId, ct))
        {
            throw ApiException.NotFound();
        }

        if (request.InstallmentId is { } namedInstallment
            && !await db.TreatmentPlanInstallments.AnyAsync(i => i.Id == namedInstallment
                && i.Plan!.PatientUserId == userId
                && i.Plan.ClinicId == scope.ClinicId, ct))
        {
            throw ApiException.NotFound();
        }

        var charges = await ChargesAsync(userId, ct);

        // What the patient already paid beyond everything they owed is spent on what they owe now, before this payment
        // is split, so the older payment's credit is used up rather than sitting there (Ahmed, Dec 19, 2026).
        await ApplyCreditAsync(userId, charges, Now, ct);

        // Reception's own choice first, then the rest oldest due first.
        if (request.AppointmentId is { } targetAppointment)
        {
            charges = [.. charges.Where(c => c.AppointmentId == targetAppointment), .. charges.Where(c => c.AppointmentId != targetAppointment)];
        }
        else if (request.InstallmentId is { } targetInstallment)
        {
            charges = [.. charges.Where(c => c.InstallmentId == targetInstallment), .. charges.Where(c => c.InstallmentId != targetInstallment)];
        }

        var left = amount;
        var allocations = new List<PaymentAllocation>();
        var now = Now;
        var paymentId = Guid.NewGuid();
        foreach (var charge in charges)
        {
            if (left <= 0)
            {
                break;
            }

            var part = Math.Min(left, charge.Remaining);
            if (part <= 0)
            {
                continue;
            }

            allocations.Add(new PaymentAllocation
            {
                ClinicId = clinicId,
                PaymentId = paymentId,
                AppointmentId = charge.AppointmentId,
                InstallmentId = charge.InstallmentId,
                AmountEgp = Math.Round(part, 2, MidpointRounding.AwayFromZero),
                CreatedAt = now,
            });
            left = Math.Round(left - part, 2, MidpointRounding.AwayFromZero);
        }

        var payment = new Payment
        {
            Id = paymentId,
            ClinicId = clinicId,
            // The split is on the allocation rows, so the payment itself belongs to the patient rather than to one visit.
            AppointmentId = null,
            PatientUserId = userId,
            AmountEgp = amount,
            CreditEgp = Math.Max(0, left),
            Status = PaymentStatus.Paid,
            Method = method,
            Provider = method == PaymentMethod.Cash ? "cash" : "desk",
            TransactionRef = string.IsNullOrWhiteSpace(reference) ? null : reference,
            RecordedByUserId = current.Id,
            CreatedAt = now,
            PaidAt = now,
        };
        db.Payments.Add(payment);
        db.PaymentAllocations.AddRange(allocations);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new PatientPaymentDto(
            payment.Id,
            userId,
            payment.AmountEgp,
            payment.CreditEgp,
            payment.Method,
            allocations.Select(a => new PaymentAllocationDto(a.AppointmentId, a.InstallmentId, a.AmountEgp)).ToList());
    }

    /// <summary>One thing the patient still owes on, with the day it fell due.</summary>
    private sealed class Charge(DateTime dueOn, Guid? appointmentId, Guid? installmentId, decimal remaining)
    {
        public DateTime DueOn { get; } = dueOn;

        public Guid? AppointmentId { get; } = appointmentId;

        public Guid? InstallmentId { get; } = installmentId;

        public decimal Remaining { get; set; } = remaining;
    }

    private async Task<List<Charge>> ChargesAsync(Guid userId, CancellationToken ct)
    {
        var charges = new List<Charge>();

        // The visits the desk collects for, at the price they carry after their discount.
        var visits = await scope.Appointments().AsNoTracking()
            .Include(a => a.Slot!)
            .Include(a => a.Service)
            .Include(a => a.Payments)
            .Where(a => a.PatientUserId == userId
                && (a.Status == AppointmentStatus.CheckedIn || a.Status == AppointmentStatus.InProgress || a.Status == AppointmentStatus.Completed))
            .ToListAsync(ct);
        var visitAllocated = await AllocatedAsync(ct, byAppointment: true);
        foreach (var visit in visits)
        {
            var price = visit.PriceEgp ?? CouponService.PriceOf(visit.Slot!.Doctor!, visit.Service) ?? 0m;
            var paid = visit.Payments
                .Where(p => p.Status is PaymentStatus.Paid or PaymentStatus.Refunding)
                .Sum(p => p.AmountEgp);
            var remaining = Math.Max(0, Math.Round(price - visit.DiscountEgp - paid - visitAllocated.GetValueOrDefault(visit.Id), 2, MidpointRounding.AwayFromZero));
            if (remaining > 0)
            {
                charges.Add(new Charge(visit.Slot!.StartsAt, visit.Id, null, remaining));
            }
        }

        // The plan installments, at what each one asks for.
        var plans = await db.TreatmentPlans.AsNoTracking()
            .Where(p => p.ClinicId == scope.ClinicId && p.PatientUserId == userId && p.Status != TreatmentPlanStatus.Cancelled)
            .Include(p => p.Installments).ThenInclude(i => i.Payments)
            .ToListAsync(ct);
        var installmentAllocated = await AllocatedAsync(ct, byAppointment: false);
        foreach (var installment in plans.SelectMany(p => p.Installments))
        {
            var paid = installment.Payments
                .Where(p => p.Status == PlanPaymentStatus.Recorded)
                .Sum(p => p.AmountEgp);
            var remaining = Math.Max(0, Math.Round(installment.AmountEgp - paid - installmentAllocated.GetValueOrDefault(installment.Id), 2, MidpointRounding.AwayFromZero));
            if (remaining > 0)
            {
                // An installment is due at the start of its day, so it sorts before a visit later the same day.
                charges.Add(new Charge(installment.DueOn.ToDateTime(TimeOnly.MinValue), null, installment.Id, remaining));
            }
        }

        return [.. charges.OrderBy(c => c.DueOn).ThenBy(c => c.AppointmentId ?? c.InstallmentId)];
    }

    /// <summary>
    /// The credit an earlier payment left behind is money the clinic already holds, so the next thing the patient owes
    /// spends it: the oldest charges first, written down as parts of the payment that held the credit, which is where the
    /// desk can see where it went (Ahmed, Dec 19, 2026).
    /// </summary>
    private async Task ApplyCreditAsync(Guid userId, List<Charge> charges, DateTime now, CancellationToken ct)
    {
        var credits = await db.Payments
            .Where(p => p.PatientUserId == userId && p.CreditEgp > 0
                && (p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunding))
            .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id)
            .ToListAsync(ct);
        if (credits.Count == 0)
        {
            return;
        }

        var owing = charges.Where(c => c.Remaining > 0).OrderBy(c => c.DueOn).ToList();
        foreach (var credit in credits)
        {
            foreach (var charge in owing)
            {
                if (credit.CreditEgp <= 0)
                {
                    break;
                }

                if (charge.Remaining <= 0)
                {
                    continue;
                }

                var part = Math.Round(Math.Min(credit.CreditEgp, charge.Remaining), 2, MidpointRounding.AwayFromZero);
                if (part <= 0)
                {
                    continue;
                }

                db.PaymentAllocations.Add(new PaymentAllocation
                {
                    ClinicId = credit.ClinicId,
                    PaymentId = credit.Id,
                    AppointmentId = charge.AppointmentId,
                    InstallmentId = charge.InstallmentId,
                    AmountEgp = part,
                    CreatedAt = now,
                });
                credit.CreditEgp = Math.Round(credit.CreditEgp - part, 2, MidpointRounding.AwayFromZero);
                charge.Remaining = Math.Round(charge.Remaining - part, 2, MidpointRounding.AwayFromZero);
            }
        }
    }

    /// <summary>What earlier desk payments already put against each visit or installment.</summary>
    private async Task<Dictionary<Guid, decimal>> AllocatedAsync(CancellationToken ct, bool byAppointment) =>
        byAppointment
            ? await db.PaymentAllocations.AsNoTracking()
                .Where(a => a.AppointmentId != null)
                .GroupBy(a => a.AppointmentId!.Value)
                .Select(g => new { Id = g.Key, Amount = g.Sum(x => x.AmountEgp) })
                .ToDictionaryAsync(x => x.Id, x => x.Amount, ct)
            : await db.PaymentAllocations.AsNoTracking()
                .Where(a => a.InstallmentId != null)
                .GroupBy(a => a.InstallmentId!.Value)
                .Select(g => new { Id = g.Key, Amount = g.Sum(x => x.AmountEgp) })
                .ToDictionaryAsync(x => x.Id, x => x.Amount, ct);
}

[ApiController]
[Route("api/v1/dashboard")]
[Authorize(Roles = Roles.Dashboard)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardPatientPaymentsController(PatientPaymentService payments) : ControllerBase
{
    /// <summary>
    /// Take money from a patient at the desk and split it across what they owe: oldest due first, or the visit or
    /// installment named in the request first and the rest oldest first. Anything left over stays as patient credit.
    /// </summary>
    [HttpPost("patients/{userId:guid}/payments")]
    [RequirePermission(PermissionKeys.PaymentsRecord)]
    [ProducesResponseType(typeof(PatientPaymentDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Record(Guid userId, RecordPatientPaymentDto request, CancellationToken ct)
    {
        var recorded = await payments.RecordAsync(userId, request, ct);
        return Created($"/api/v1/dashboard/payments/{recorded.Id}", recorded);
    }
}
