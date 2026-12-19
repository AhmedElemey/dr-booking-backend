using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Payments;

/// <summary>What one patient owes the clinic: everything charged, everything recorded as paid, and the difference.</summary>
public sealed record PatientBalanceDto(Guid UserId, string FullName, string Phone, decimal TotalEgp, decimal PaidEgp, decimal RemainingEgp);

/// <summary>
/// A patient's running balance over the visits the clinic collects for. The total is what those visits charge (the visit
/// price after the discount it carries); the paid side is every recorded payment that still stands, so a refunded one no
/// longer counts; the remaining is the difference, and it goes below zero when a patient paid more than the visits charge.
/// The plan's priced items and the chart's priced procedures join the total when items 10 and 3 land; today a visit's own
/// price is the only charge there is.
/// </summary>
public sealed class PatientBalanceService(MoonlightDbContext db, DashboardScope scope)
{
    public async Task<(List<PatientBalanceDto> Items, int Total)> ListAsync(string? search, bool onlyOwing, PageRequest page, CancellationToken ct)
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

        // Money in hand: a payment that is paid, or one whose refund is still going through. A refunded payment is money
        // that came and went, so it is not part of what the patient has paid.
        var paidRows = await db.Payments.AsNoTracking()
            .Where(p => (p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunding)
                && scope.Appointments().Any(a => a.Id == p.AppointmentId))
            .Select(p => new { p.AmountEgp, p.Appointment!.PatientUserId })
            .ToListAsync(ct);
        var paid = new Dictionary<Guid, decimal>();
        foreach (var row in paidRows)
        {
            paid[row.PatientUserId] = paid.GetValueOrDefault(row.PatientUserId) + row.AmountEgp;
        }

        var patientIds = totals.Keys.Union(paid.Keys).ToList();
        if (patientIds.Count == 0)
        {
            return ([], 0);
        }

        var users = await db.Users.AsNoTracking()
            .Where(u => patientIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FullName, u.Phone, u.IsActive })
            .ToListAsync(ct);

        IEnumerable<PatientBalanceDto> rows = users.Select(u =>
        {
            var total = totals.GetValueOrDefault(u.Id);
            var paidEgp = paid.GetValueOrDefault(u.Id);
            // A deactivated account's phone is scrubbed the same way the patients list scrubs it.
            var phone = !u.IsActive && u.Phone.StartsWith('~') ? "" : u.Phone;
            return new PatientBalanceDto(u.Id, u.FullName ?? "", phone, total, paidEgp, total - paidEgp);
        });

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            rows = rows.Where(r => r.FullName.Contains(term, StringComparison.OrdinalIgnoreCase) || r.Phone.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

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
}
