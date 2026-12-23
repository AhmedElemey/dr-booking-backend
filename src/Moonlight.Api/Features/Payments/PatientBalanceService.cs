using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Payments;

/// <summary>What one patient owes the clinic: everything charged, everything recorded as paid, and the difference.</summary>
public sealed record PatientBalanceDto(Guid UserId, string FullName, string Phone, decimal TotalEgp, decimal PaidEgp, decimal RemainingEgp);

/// <summary>
/// A patient's running balance over everything the clinic collects for: the visits and the treatment plans. The total is
/// what those charge (a visit's price after the discount it carries, a plan's priced items); the paid side is every
/// recorded payment that still stands, a refunded visit payment or a cancelled plan payment no longer counting; the
/// remaining is the difference, and it goes below zero when a patient paid more than the clinic charged. The chart's
/// priced procedures join the total when item 3 lands.
/// </summary>
public sealed class PatientBalanceService(MoonlightDbContext db, DashboardScope scope, CurrentUser current, PermissionService permissions)
{
    public async Task<(List<PatientBalanceDto> Items, int Total)> ListAsync(string? search, bool onlyOwing, PageRequest page, CancellationToken ct)
    {
        var (totals, paid) = await ComputeAsync(ct);

        var patientIds = totals.Keys.Union(paid.Keys).ToList();
        if (patientIds.Count == 0)
        {
            return ([], 0);
        }

        var users = await db.Users.AsNoTracking()
            .Where(u => patientIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FullName, u.Phone, u.IsActive })
            .ToListAsync(ct);

        // F1: the number only for a caller the clinic gave patients.phone, and the search may not spell out a number the
        // caller may not read: a complete normalised number still finds the patient, a fragment matches names only
        // (Claude's review, Dec 23, 2026).
        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var wholeNumber = term is not null && !phoneVisible && PhoneNumber.TryNormalize(term, out var e164) ? e164 : null;
        IEnumerable<PatientBalanceDto> rows = users
            .Where(u => term is null
                || (u.FullName ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)
                || (phoneVisible
                    ? u.Phone.Contains(term, StringComparison.OrdinalIgnoreCase)
                    : wholeNumber is not null && u.Phone == wholeNumber))
            .Select(u =>
            {
                var total = totals.GetValueOrDefault(u.Id);
                var paidEgp = paid.GetValueOrDefault(u.Id);
                // A deactivated account's phone is scrubbed the same way the patients list scrubs it.
                var phone = PatientPhoneField.For(u.Phone, u.IsActive, phoneVisible);
                return new PatientBalanceDto(u.Id, u.FullName ?? "", phone, total, paidEgp, total - paidEgp);
            });

        if (onlyOwing)
        {
            rows = rows.Where(r => r.RemainingEgp > 0);
        }

        var all = rows
            .OrderByDescending(r => r.RemainingEgp)
            .ThenBy(r => r.FullName, StringComparer.Ordinal)
            .ThenBy(r => r.UserId)
            .ToList();
        return (all.Skip(page.Skip).Take(page.PageSize).ToList(), all.Count);
    }

    /// <summary>
    /// What every patient was charged and what the clinic still holds of their money, before the screen narrows it to
    /// a page. The balances screen and one patient's figure both read it here, so a receipt can never disagree with
    /// the screen the same person is looking at.
    /// </summary>
    private async Task<(Dictionary<Guid, decimal> Totals, Dictionary<Guid, decimal> Paid)> ComputeAsync(CancellationToken ct)
    {
        // The three states the desk collects in, the same set mark-paid accepts: a cancelled visit or a no-show charges
        // nothing, and a booking nobody has arrived for is not a debt yet.
        var visits = await scope.Appointments().AsNoTracking()
            .Include(a => a.Slot!).ThenInclude(s => s.Doctor)
            .Include(a => a.Service)
            .Where(a => a.Status == AppointmentStatus.CheckedIn || a.Status == AppointmentStatus.InProgress || a.Status == AppointmentStatus.Completed)
            .ToListAsync(ct);

        var totals = new Dictionary<Guid, decimal>();
        foreach (var visit in visits)
        {
            var price = visit.PriceEgp ?? CouponService.PriceOf(visit.Slot!.Doctor!, visit.Service) ?? 0m;
            var charge = Math.Max(0, price - visit.DiscountEgp);
            totals[visit.PatientUserId] = totals.GetValueOrDefault(visit.PatientUserId) + charge;
        }

        // A treatment plan is a charge like a visit: its priced items are what the patient owes for it, whatever is
        // scheduled and whatever has been paid against it (item 10).
        // A draft plan is not a charge yet, and a cancelled one never was.
        var plansQuery = db.TreatmentPlans.AsNoTracking()
            .Where(p => p.ClinicId == scope.ClinicId
                && (p.Status == TreatmentPlanStatus.Active || p.Status == TreatmentPlanStatus.Completed));
        // A doctor who is not the clinic's admin reads the money of his own plans only, the scope the rest of the app
        // gives him (Ahmed, Dec 19, 2026).
        if (scope.IsDoctor && !scope.IsClinicAdmin)
        {
            var doctorId = current.DoctorId ?? throw new ApiException(ErrorCodes.Forbidden);
            plansQuery = plansQuery.Where(p => p.DoctorId == doctorId);
        }

        var plans = await plansQuery
            .Include(p => p.Stages).ThenInclude(s => s.Items)
            .Include(p => p.Installments).ThenInclude(i => i.Payments)
            .ToListAsync(ct);
        foreach (var plan in plans)
        {
            totals[plan.PatientUserId] = totals.GetValueOrDefault(plan.PatientUserId) + PlanTotal(plan);
        }

        // A priced procedure on the chart is a charge of its own, unless a plan already carries that same procedure on that
        // same tooth: the two are one treatment and are counted once (Ahmed, Dec 19, 2026).
        var planned = new HashSet<(Guid Patient, Guid Procedure, int? Tooth)>();
        foreach (var plan in plans)
        {
            foreach (var item in plan.Stages.SelectMany(s => s.Items))
            {
                if (item.ProcedureId is { } procedure)
                {
                    planned.Add((plan.PatientUserId, procedure, item.Tooth));
                }
            }
        }

        // Only a procedure that has actually been done is a charge: a planned one or one still in progress is not owed yet
        // (Ahmed, Dec 19, 2026).
        var chartQuery = db.ToothEntries.AsNoTracking()
            .Where(t => t.ClinicId == scope.ClinicId && t.PriceEgp != null && t.PriceEgp > 0 && t.Status == ToothEntryStatus.Done);
        if (scope.IsDoctor && !scope.IsClinicAdmin)
        {
            var doctorId = current.DoctorId ?? throw new ApiException(ErrorCodes.Forbidden);
            chartQuery = chartQuery.Where(t => t.DoctorId == doctorId);
        }

        var chartEntries = await chartQuery
            .Select(t => new { t.PatientUserId, t.ProcedureId, t.Tooth, Price = t.PriceEgp!.Value })
            .ToListAsync(ct);
        foreach (var entry in chartEntries)
        {
            if (entry.ProcedureId is { } procedure && planned.Contains((entry.PatientUserId, procedure, entry.Tooth)))
            {
                continue;
            }

            totals[entry.PatientUserId] = totals.GetValueOrDefault(entry.PatientUserId) + entry.Price;
        }

        // Money in hand: a payment that is paid, or one whose refund is still going through. A refunded payment is money
        // that came and went, so it is not part of what the patient has paid.
        // A payment names its patient when the desk took it (so a plan-only payment or credit still belongs to somebody);
        // the older rows fall back to the appointment they were recorded against.
        // The same scope the payments list uses: the clinic's visits, and the payments the desk took against one of its
        // patients. A doctor who is not the clinic's admin therefore never sees another doctor's money here either.
        // The same rows the payments list shows, from the one place that decides them: a payment the desk took against a
        // patient account counts here even when that patient has no visit at this clinic (Ahmed, Dec 22, 2026).
        var paidRows = await scope.Payments().AsNoTracking()
            .Where(p => p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunding)
            // What the clinic still holds: the amount less what has already been given back, so a partly refunded payment
            // raises the patient's balance by the part that went back (Ahmed, Dec 21, 2026).
            .Select(p => new { Paid = p.AmountEgp - p.RefundedEgp, PatientUserId = p.PatientUserId ?? p.Appointment!.PatientUserId })
            .ToListAsync(ct);
        var paid = new Dictionary<Guid, decimal>();
        foreach (var row in paidRows)
        {
            paid[row.PatientUserId] = paid.GetValueOrDefault(row.PatientUserId) + row.Paid;
        }

        // Plan money the clinic took, on the same rule: a cancelled payment keeps its row but is not money in.
        foreach (var plan in plans)
        {
            var planPaid = plan.Installments
                .SelectMany(i => i.Payments)
                .Where(p => p.Status == PlanPaymentStatus.Recorded)
                .Sum(p => p.AmountEgp);
            paid[plan.PatientUserId] = paid.GetValueOrDefault(plan.PatientUserId) + planPaid;
        }


        return (totals, paid);
    }

    /// <summary>
    /// One patient's remaining, on the same rule the balances screen uses: null when the caller's own scope does not put
    /// that patient on the screen at all, so a receipt never prints a figure the screen hides from the same person.
    /// </summary>
    public async Task<decimal?> RemainingForAsync(Guid patientUserId, CancellationToken ct)
    {
        var (totals, paid) = await ComputeAsync(ct);
        if (!totals.ContainsKey(patientUserId) && !paid.ContainsKey(patientUserId))
        {
            return null;
        }

        return totals.GetValueOrDefault(patientUserId) - paid.GetValueOrDefault(patientUserId);
    }

    // What a plan charges: its priced items at their quantities, minus the admin's discount, to the piaster.
    private static decimal PlanTotal(TreatmentPlan plan) => plan.NetTotalEgp();
}
