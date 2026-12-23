using System.Globalization;
using System.Net.Mime;
using System.Text;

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

namespace Moonlight.Api.Features.Reports;

public enum ReportGroupBy
{
    Day,
    Week,
    Month,
}

public sealed record BookingTotalsDto(int Booked, int Completed, int Cancelled, int NoShow, double CancellationRate);

public sealed record BookingPeriodDto(string Period, int Booked, int Completed, int Cancelled, int NoShow);

public sealed record BookingByDoctorDto(Guid DoctorId, string Name, int Booked, int Completed);

public sealed record BookingByServiceDto(Guid? ServiceId, string Name, int Booked, int Completed);

public sealed record BookingBySourceDto(int Patient, int Staff);

/// <summary>No-shows by the reason the desk recorded. Visits closed without one are counted as <c>Unspecified</c>.</summary>
public sealed record BookingNoShowReasonDto(string Reason, int Count);

/// <summary>
/// How the clinic's patients said they found it (F10.4): one row per fixed code that was chosen, and one row for the
/// bookings with no answer (<see cref="ReportService.NotAnswered"/>).
/// </summary>
public sealed record BookingReferralSourceDto(string Source, int Count);

public sealed record BookingsReportDto(
    BookingTotalsDto Totals,
    IReadOnlyList<BookingPeriodDto> Series,
    IReadOnlyList<BookingByDoctorDto> ByDoctor,
    IReadOnlyList<BookingByServiceDto> ByService,
    BookingBySourceDto BySource,
    IReadOnlyList<BookingNoShowReasonDto> NoShowByReason,
    // Null unless the referralSource switch is on for the clinic and the caller is its admin (Ahmed, Dec 22, 2026).
    IReadOnlyList<BookingReferralSourceDto>? ByReferralSource = null);

/// <summary>
/// The clinic's money for the period. <c>CollectedEgp</c> is every payment that still stands, the visit payments and the
/// treatment-plan installments together. The visit money is split by the way it came in (Online is the provider's money;
/// Cash, InstaPay and Wallet are what the desk wrote down), and the plan money carries its own three columns so it is
/// never read as cash the clinic holds (Ahmed, Dec 19, 2026).
/// </summary>
public sealed record RevenueTotalsDto(
    decimal ExpectedEgp,
    decimal CollectedEgp,
    decimal OnlineEgp,
    decimal CashEgp,
    decimal DiscountsEgp,
    decimal RefundsEgp,
    decimal InstaPayEgp = 0m,
    decimal WalletEgp = 0m,
    decimal PlanCashEgp = 0m,
    decimal PlanInstaPayEgp = 0m,
    decimal PlanWalletEgp = 0m,
    // What treatment-plan discounts took off in the period, by the day each discount was applied. It is part of
    // DiscountsEgp above and never subtracted from collected money: a discount is money the clinic agreed not to ask for,
    // so what was collected is already lower and counting the discount again would take it off twice (F8, Dec 22, 2026).
    decimal PlanDiscountsEgp = 0m);

// The period's money the same way, and the doctor's too, so the series and the by-doctor rows add up to the totals
// instead of leaving the plan money only in the summary line.
public sealed record RevenuePeriodDto(
    string Period,
    decimal ExpectedEgp,
    decimal CollectedEgp,
    decimal PlanCashEgp = 0m,
    decimal PlanInstaPayEgp = 0m,
    decimal PlanWalletEgp = 0m,
    // What was given back in this period, by the day of the refund: a refund of a visit from an earlier month lands in
    // the month it was given back in, never in the month of the visit (Ahmed, Dec 21, 2026).
    decimal RefundsEgp = 0m,
    decimal PlanDiscountsEgp = 0m);

// A row is one doctor, or — with a null id and a null name — the money that belongs to no doctor at all, so the table
// adds up to the report's collected figure (Ahmed, Dec 22, 2026).
public sealed record RevenueByDoctorDto(
    Guid? DoctorId,
    string? Name,
    decimal ExpectedEgp,
    decimal CollectedEgp,
    decimal PlanCashEgp = 0m,
    decimal PlanInstaPayEgp = 0m,
    decimal PlanWalletEgp = 0m);

public sealed record RevenueReportDto(RevenueTotalsDto Totals, IReadOnlyList<RevenuePeriodDto> Series, IReadOnlyList<RevenueByDoctorDto> ByDoctor);

// Reports over the caller's scope, by clinic-local date of the appointment (payments: of the payment / refund).
public sealed class ReportService(MoonlightDbContext db, DashboardScope scope, PermissionService permissions, FeatureService features, Language lang, TimeProvider clock)
{
    public const int MaxRangeDays = 366;

    /// <summary>The bucket for a no-show the desk closed without a reason.</summary>
    public const string UnspecifiedReason = "Unspecified";

    /// <summary>The bucket for bookings where the patient did not say how they found the clinic.</summary>
    public const string NotAnswered = "not_answered";

    public async Task<BookingsReportDto> BookingsAsync(DateOnly? from, DateOnly? to, Guid? doctorId, ReportGroupBy groupBy, CancellationToken ct)
    {
        // A doctor's bookings report is his own; the clinic's whole is the admin's and the desk's (Ahmed, Dec 20, 2026).
        // The scope already narrows a doctor's visits to his own, so this states the rule where the report is built, and
        // refuses the one call that would otherwise answer an empty report: a doctor asking for another doctor.
        var effectiveDoctorId = await BookingScopeDoctorAsync(doctorId, ct);
        var (zone, fromDate, toDate) = await ResolveRangeAsync(from, to, ct);
        var rows = await LoadAppointmentsAsync(zone, fromDate, toDate, effectiveDoctorId, ct);

        var totals = new BookingTotalsDto(
            rows.Count,
            rows.Count(r => r.Status == AppointmentStatus.Completed),
            rows.Count(r => r.Status == AppointmentStatus.Cancelled),
            rows.Count(r => r.Status == AppointmentStatus.NoShow),
            rows.Count == 0 ? 0 : Math.Round((double)rows.Count(r => r.Status == AppointmentStatus.Cancelled) / rows.Count, 4));

        var series = Periods(fromDate, toDate, groupBy).Select(p =>
        {
            var inPeriod = rows.Where(r => PeriodOf(r.Date, groupBy) == p).ToList();
            return new BookingPeriodDto(
                p,
                inPeriod.Count,
                inPeriod.Count(r => r.Status == AppointmentStatus.Completed),
                inPeriod.Count(r => r.Status == AppointmentStatus.Cancelled),
                inPeriod.Count(r => r.Status == AppointmentStatus.NoShow));
        }).ToList();

        var byDoctor = rows.GroupBy(r => r.DoctorId)
            .Select(g => new BookingByDoctorDto(g.Key, g.First().DoctorName, g.Count(), g.Count(r => r.Status == AppointmentStatus.Completed)))
            .OrderByDescending(d => d.Booked).ThenBy(d => d.Name, StringComparer.Ordinal).ToList();
        var byService = rows.GroupBy(r => r.ServiceId)
            .Select(g => new BookingByServiceDto(g.Key, g.First().ServiceName, g.Count(), g.Count(r => r.Status == AppointmentStatus.Completed)))
            .OrderByDescending(d => d.Booked).ThenBy(d => d.Name, StringComparer.Ordinal).ToList();
        var bySource = new BookingBySourceDto(rows.Count(r => r.ByPatient), rows.Count(r => !r.ByPatient));
        // Why patients did not turn up, as the desk recorded it. A visit closed before the reason existed, or closed
        // in a hurry, is counted as Unspecified rather than dropped, so the counts add up to the no-show total.
        var noShowByReason = rows
            .Where(r => r.Status == AppointmentStatus.NoShow)
            .GroupBy(r => r.NoShowReason)
            .Select(g => new BookingNoShowReasonDto(g.Key?.ToString() ?? UnspecifiedReason, g.Count()))
            .OrderByDescending(r => r.Count)
            .ThenBy(r => r.Reason, StringComparer.Ordinal)
            .ToList();
        // How patients found the clinic is the admin's to read, and only while the clinic has the switch on. Every other
        // caller gets no field at all rather than a count they were not meant to see. The bookings with no answer are
        // always listed, so the rows add up to the booked total.
        List<BookingReferralSourceDto>? byReferralSource = null;
        if (scope.IsClinicAdmin && features.IsEnabled(FeatureKeys.ReferralSource, scope.ClinicId))
        {
            byReferralSource = ReferralSources.All
                .Select(code => new BookingReferralSourceDto(code, rows.Count(r => r.ReferralSource == code)))
                .Where(r => r.Count > 0)
                .OrderByDescending(r => r.Count)
                .ThenBy(r => r.Source, StringComparer.Ordinal)
                .ToList();
            byReferralSource.Add(new BookingReferralSourceDto(NotAnswered, rows.Count(r => r.ReferralSource is null)));
        }

        return new BookingsReportDto(totals, series, byDoctor, byService, bySource, noShowByReason, byReferralSource);
    }

    public async Task<RevenueReportDto> RevenueAsync(DateOnly? from, DateOnly? to, Guid? doctorId, ReportGroupBy groupBy, CancellationToken ct)
    {
        // The money stays with the clinic admin by default, the same as the finance screens: reception runs the clinic's
        // day and reads the bookings report, but what the clinic earned is not theirs to see (Ahmed, Dec 12, 2026). The
        // owner can open it for someone from the permission matrix, so the check is the permission, not the admin flag.
        await permissions.RequireAsync(PermissionKeys.ReportsRevenue, ct);

        var (zone, fromDate, toDate) = await ResolveRangeAsync(from, to, ct);
        var rows = await LoadAppointmentsAsync(zone, fromDate, toDate, doctorId, ct);
        var (start, end) = ClinicTime.DayRangeUtc(fromDate, toDate, zone);

        var appointmentIds = scope.Appointments().Select(a => a.Id);
        var paymentsQuery = db.Payments.AsNoTracking().Include(p => p.Appointment!).ThenInclude(a => a.Slot!).ThenInclude(s => s.Doctor)
            // A desk payment can belong to the patient rather than to one visit (it may cover a plan or leave credit),
            // so it is counted by its own patient column; the older rows are found through their appointment.
            .Where(p => p.PatientUserId != null || appointmentIds.Contains(p.AppointmentId!.Value));
        if (doctorId is { } d)
        {
            paymentsQuery = paymentsQuery.Where(p => p.Appointment!.Slot!.DoctorId == d);
        }

        var paid = await paymentsQuery.Where(p => (p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunded || p.Status == PaymentStatus.Refunding) && p.PaidAt >= start && p.PaidAt < end).ToListAsync(ct);

        // The refunds are the refund rows themselves, by the day the money went back, so a part of a payment counts in
        // its own period and a payment that was given back in parts is not counted as one refunded payment.
        var refundQuery = db.PaymentRefunds.AsNoTracking().Where(r => r.ClinicId == scope.ClinicId && r.CreatedAt >= start && r.CreatedAt < end);
        if (doctorId is { } refundDoctor)
        {
            var visitsOfDoctor = scope.Appointments().Where(a => a.Slot!.DoctorId == refundDoctor).Select(a => a.Id);
            refundQuery = refundQuery.Where(r => r.AppointmentId != null && visitsOfDoctor.Contains(r.AppointmentId.Value));
        }

        var refunded = await refundQuery.Select(r => new { r.AmountEgp, r.CreatedAt }).ToListAsync(ct);

        // Plan installments are money the clinic took too, and they follow the same doctor scoping the visits use: a plan
        // belongs to the doctor named on it, so the doctor filter picks that doctor's plans, and a doctor who is not the
        // clinic admin reads only his own. A cancelled payment keeps its row but is not money in (Ahmed, Dec 19, 2026).
        var planQuery = db.TreatmentPlanPayments.AsNoTracking()
            .Where(p => p.ClinicId == scope.ClinicId && p.Status == PlanPaymentStatus.Recorded
                && p.PaidOn >= fromDate && p.PaidOn <= toDate);
        if (doctorId is { } onlyDoctor)
        {
            planQuery = planQuery.Where(p => p.Installment!.Plan!.DoctorId == onlyDoctor);
        }

        if (scope.OwnDoctorId is { } ownDoctor)
        {
            planQuery = planQuery.Where(p => p.Installment!.Plan!.DoctorId == ownDoctor);
        }

        var planPaid = await planQuery
            .Select(p => new { p.AmountEgp, p.Method, p.PaidOn, DoctorId = p.Installment!.Plan!.DoctorId })
            .ToListAsync(ct);
        var planDoctorIds = planPaid.Where(p => p.DoctorId is not null).Select(p => p.DoctorId!.Value).Distinct().ToList();
        var planDoctorNames = new Dictionary<Guid, string>();
        if (planDoctorIds.Count > 0)
        {
            var planDoctors = await db.Doctors.AsNoTracking().Where(d => planDoctorIds.Contains(d.Id))
                .Select(d => new { d.Id, d.NameAr, d.NameEn }).ToListAsync(ct);
            planDoctorNames = planDoctors.ToDictionary(d => d.Id, d => lang.Pick(d.NameAr, d.NameEn));
        }

        // Plan discounts, by the clinic-local day the admin applied them, with the same doctor scoping as the plan money.
        var discountQuery = db.TreatmentPlans.AsNoTracking()
            .Where(p => p.ClinicId == scope.ClinicId && p.DiscountEgp > 0 && p.DiscountAt >= start && p.DiscountAt < end);
        if (doctorId is { } discountDoctor)
        {
            discountQuery = discountQuery.Where(p => p.DoctorId == discountDoctor);
        }

        if (scope.OwnDoctorId is { } discountOwn)
        {
            discountQuery = discountQuery.Where(p => p.DoctorId == discountOwn);
        }

        var planDiscounts = await discountQuery.Select(p => new { p.DiscountEgp, p.DiscountAt }).ToListAsync(ct);

        var completed = rows.Where(r => r.Status == AppointmentStatus.Completed).ToList();
        var totals = new RevenueTotalsDto(
            completed.Sum(r => r.Total),
            paid.Sum(p => p.AmountEgp) + planPaid.Sum(p => p.AmountEgp),
            paid.Where(p => p.Method == PaymentMethod.Online).Sum(p => p.AmountEgp),
            paid.Where(p => p.Method == PaymentMethod.Cash).Sum(p => p.AmountEgp),
            rows.Where(r => r.Status != AppointmentStatus.Cancelled).Sum(r => r.Discount) + planDiscounts.Sum(d => d.DiscountEgp),
            refunded.Sum(r => r.AmountEgp),
            paid.Where(p => p.Method == PaymentMethod.InstaPay).Sum(p => p.AmountEgp),
            paid.Where(p => p.Method == PaymentMethod.Wallet).Sum(p => p.AmountEgp),
            planPaid.Where(p => p.Method == PlanPaymentMethod.Cash).Sum(p => p.AmountEgp),
            planPaid.Where(p => p.Method == PlanPaymentMethod.InstaPay).Sum(p => p.AmountEgp),
            planPaid.Where(p => p.Method == PlanPaymentMethod.Wallet).Sum(p => p.AmountEgp),
            planDiscounts.Sum(d => d.DiscountEgp));

        var series = Periods(fromDate, toDate, groupBy).Select(p =>
        {
            var planInPeriod = planPaid.Where(x => PeriodOf(x.PaidOn, groupBy) == p).ToList();
            return new RevenuePeriodDto(
                p,
                completed.Where(r => PeriodOf(r.Date, groupBy) == p).Sum(r => r.Total),
                paid.Where(x => PeriodOf(ClinicTime.LocalDate(x.PaidAt!.Value, zone), groupBy) == p).Sum(x => x.AmountEgp)
                    + planInPeriod.Sum(x => x.AmountEgp),
                planInPeriod.Where(x => x.Method == PlanPaymentMethod.Cash).Sum(x => x.AmountEgp),
                planInPeriod.Where(x => x.Method == PlanPaymentMethod.InstaPay).Sum(x => x.AmountEgp),
                planInPeriod.Where(x => x.Method == PlanPaymentMethod.Wallet).Sum(x => x.AmountEgp),
                refunded.Where(x => PeriodOf(ClinicTime.LocalDate(x.CreatedAt, zone), groupBy) == p).Sum(x => x.AmountEgp),
                planDiscounts.Where(x => PeriodOf(ClinicTime.LocalDate(x.DiscountAt!.Value, zone), groupBy) == p).Sum(x => x.DiscountEgp));
        }).ToList();

        var byDoctor = rows.Select(r => (DoctorId: r.DoctorId, DoctorName: r.DoctorName))
            // A desk payment can belong to the patient rather than to one visit, so only a visit payment names a doctor.
            .Concat(paid.Where(p => p.Appointment is not null).Select(p => (DoctorId: p.Appointment!.Slot!.DoctorId, DoctorName: Name(p.Appointment.Slot.Doctor!))))
            .Concat(planPaid.Where(p => p.DoctorId is { } id && planDoctorNames.ContainsKey(id)).Select(p => (DoctorId: p.DoctorId!.Value, DoctorName: planDoctorNames[p.DoctorId!.Value])))
            .Distinct()
            .GroupBy(x => x.DoctorId).Select(g => g.First())
            .Select(x =>
            {
                var planOfDoctor = planPaid.Where(p => p.DoctorId == x.DoctorId).ToList();
                return new RevenueByDoctorDto(
                    x.DoctorId,
                    x.DoctorName,
                    completed.Where(r => r.DoctorId == x.DoctorId).Sum(r => r.Total),
                    paid.Where(p => p.Appointment is not null && p.Appointment.Slot!.DoctorId == x.DoctorId).Sum(p => p.AmountEgp) + planOfDoctor.Sum(p => p.AmountEgp),
                    planOfDoctor.Where(p => p.Method == PlanPaymentMethod.Cash).Sum(p => p.AmountEgp),
                    planOfDoctor.Where(p => p.Method == PlanPaymentMethod.InstaPay).Sum(p => p.AmountEgp),
                    planOfDoctor.Where(p => p.Method == PlanPaymentMethod.Wallet).Sum(p => p.AmountEgp));
            })
            .OrderByDescending(x => x.CollectedEgp).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();

        // The money the report cannot put on a doctor: a desk payment the clinic kept on the patient (a plan, or credit)
        // rather than on one visit, and a plan whose own doctor is empty. Without this row the table adds up to less than
        // the report's collected figure, and the clinic reads the table against that figure (Ahmed, Dec 22, 2026).
        // A doctor filter leaves it out: money with no doctor is nobody's row.
        var unattributed = paid.Where(p => p.Appointment is null).ToList();
        var unattributedPlans = planPaid.Where(p => p.DoctorId is null).ToList();
        if (unattributed.Count > 0 || unattributedPlans.Count > 0)
        {
            byDoctor.Add(new RevenueByDoctorDto(
                null,
                null,
                0m,
                unattributed.Sum(p => p.AmountEgp) + unattributedPlans.Sum(p => p.AmountEgp),
                unattributedPlans.Where(p => p.Method == PlanPaymentMethod.Cash).Sum(p => p.AmountEgp),
                unattributedPlans.Where(p => p.Method == PlanPaymentMethod.InstaPay).Sum(p => p.AmountEgp),
                unattributedPlans.Where(p => p.Method == PlanPaymentMethod.Wallet).Sum(p => p.AmountEgp)));
        }

        return new RevenueReportDto(totals, series, byDoctor);
    }

    // ---- CSV (UTF-8 with BOM so Excel shows Arabic) -------------------------------------------------------------------

    public static byte[] ToCsv(BookingsReportDto report)
    {
        var lines = new List<string> { "period,booked,completed,cancelled,noShow" };
        lines.AddRange(report.Series.Select(s => string.Join(',', Csv(s.Period), s.Booked, s.Completed, s.Cancelled, s.NoShow)));
        lines.Add(string.Join(',', "total", report.Totals.Booked, report.Totals.Completed, report.Totals.Cancelled, report.Totals.NoShow));
        // A second block under the same file: the no-show reasons, so the reason travels with the export too.
        if (report.NoShowByReason.Count > 0)
        {
            lines.Add("");
            lines.Add("reason,noShow");
            lines.AddRange(report.NoShowByReason.Select(r => string.Join(',', Csv(r.Reason), r.Count)));
            lines.Add(string.Join(',', "total", report.NoShowByReason.Sum(r => r.Count)));
        }

        // A third block for the admin: how patients found the clinic. Absent for everyone else, so the file never
        // carries what the screen would not show.
        if (report.ByReferralSource is { } sources)
        {
            lines.Add("");
            lines.Add("referralSource,booked");
            lines.AddRange(sources.Select(r => string.Join(',', Csv(r.Source), r.Count)));
            lines.Add(string.Join(',', "total", sources.Sum(r => r.Count)));
        }

        return Encode(lines);
    }

    public static byte[] ToCsv(RevenueReportDto report)
    {
        // Both splits travel in one row per period: the visits' money by the way it came in, and the plan money the same
        // way. The visit methods are left empty per period because the series does not break them out; the total row
        // carries all of them.
        var lines = new List<string> { "period,expectedEgp,collectedEgp,onlineEgp,cashEgp,instapayEgp,walletEgp,refundsEgp,planCashEgp,planInstaPayEgp,planWalletEgp,discountsEgp,planDiscountsEgp" };
        lines.AddRange(report.Series.Select(s => string.Join(',', Csv(s.Period), Money(s.ExpectedEgp), Money(s.CollectedEgp),
            string.Empty, string.Empty, string.Empty, string.Empty, Money(s.RefundsEgp),
            Money(s.PlanCashEgp), Money(s.PlanInstaPayEgp), Money(s.PlanWalletEgp), string.Empty, Money(s.PlanDiscountsEgp))));
        lines.Add(string.Join(',', "total", Money(report.Totals.ExpectedEgp), Money(report.Totals.CollectedEgp),
            Money(report.Totals.OnlineEgp), Money(report.Totals.CashEgp), Money(report.Totals.InstaPayEgp),
            Money(report.Totals.WalletEgp), Money(report.Totals.RefundsEgp), Money(report.Totals.PlanCashEgp),
            Money(report.Totals.PlanInstaPayEgp), Money(report.Totals.PlanWalletEgp), Money(report.Totals.DiscountsEgp),
            Money(report.Totals.PlanDiscountsEgp)));
        return Encode(lines);
    }

    private static byte[] Encode(IEnumerable<string> lines) =>
        [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n")];

    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Csv(string value) => value.Contains(',') || value.Contains('"') ? $"\"{value.Replace("\"", "\"\"")}\"" : value;

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    private sealed record Row(
        DateOnly Date,
        AppointmentStatus Status,
        NoShowReason? NoShowReason,
        Guid DoctorId,
        string DoctorName,
        Guid? ServiceId,
        string ServiceName,
        bool ByPatient,
        string? ReferralSource,
        decimal Total,
        decimal Discount);

    /// <summary>
    /// Whose visits the bookings report counts: a doctor's own, whatever he asks for, and the clinic's whole for the
    /// clinic admin and the desk, narrowed to one doctor only when they name him. A doctor who names a colleague of his
    /// own clinic is refused rather than handed an empty report; a doctor id from anywhere else keeps the old empty
    /// answer, so the answer never says whether that doctor exists.
    /// </summary>
    private async Task<Guid?> BookingScopeDoctorAsync(Guid? doctorId, CancellationToken ct)
    {
        if (scope.OwnDoctorId is not { } own)
        {
            return doctorId;
        }

        if (doctorId is { } asked && asked != own && await db.Doctors.AnyAsync(d => d.Id == asked && d.ClinicId == scope.ClinicId, ct))
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        return own;
    }

    private async Task<(TimeZoneInfo Zone, DateOnly From, DateOnly To)> ResolveRangeAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = ClinicTime.FindZone((await scope.RequireClinicAsync(ct)).Timezone);
        var today = ClinicTime.LocalDate(clock.GetUtcNow().UtcDateTime, zone);
        var toDate = to ?? today;
        var fromDate = from ?? toDate.AddDays(-29);
        if (toDate < fromDate || toDate.DayNumber - fromDate.DayNumber + 1 > MaxRangeDays)
        {
            throw ApiException.Validation("to", $"The date range must be between 1 and {MaxRangeDays} days.");
        }

        return (zone, fromDate, toDate);
    }

    private async Task<List<Row>> LoadAppointmentsAsync(TimeZoneInfo zone, DateOnly from, DateOnly to, Guid? doctorId, CancellationToken ct)
    {
        var (start, end) = ClinicTime.DayRangeUtc(from, to, zone);
        var query = scope.Appointments().AsNoTracking()
            .Include(a => a.Slot!).ThenInclude(s => s.Doctor)
            .Include(a => a.Service)
            .Where(a => a.Slot!.StartsAt >= start && a.Slot.StartsAt < end);
        if (doctorId is { } d)
        {
            query = query.Where(a => a.Slot!.DoctorId == d);
        }

        var appointments = await query.ToListAsync(ct);
        return appointments.Select(a =>
        {
            var price = a.PriceEgp ?? CouponService.PriceOf(a.Slot!.Doctor!, a.Service) ?? 0m;
            return new Row(
                ClinicTime.LocalDate(a.Slot!.StartsAt, zone),
                a.Status,
                a.NoShowReason,
                a.Slot.DoctorId,
                Name(a.Slot.Doctor!),
                a.ServiceId,
                a.Service is null ? lang.Pick("بدون خدمة", "No service") : lang.Pick(a.Service.NameAr, a.Service.NameEn),
                a.CreatedByUserId == a.PatientUserId,
                a.ReferralSource,
                Math.Max(0, price - a.DiscountEgp),
                a.DiscountEgp);
        }).ToList();
    }

    private string Name(Doctor doctor) => lang.Pick(doctor.NameAr, doctor.NameEn);

    /// <summary>Day: yyyy-MM-dd. Week: the Monday that starts the week, yyyy-MM-dd. Month: yyyy-MM.</summary>
    public static string PeriodOf(DateOnly date, ReportGroupBy groupBy) => groupBy switch
    {
        ReportGroupBy.Week => date.AddDays(-(((int)date.DayOfWeek + 6) % 7)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ReportGroupBy.Month => date.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        _ => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    };

    // Every period of the range, so charts have no gaps.
    private static List<string> Periods(DateOnly from, DateOnly to, ReportGroupBy groupBy)
    {
        var keys = new List<string>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            var key = PeriodOf(date, groupBy);
            if (keys.Count == 0 || keys[^1] != key)
            {
                keys.Add(key);
            }
        }

        return keys;
    }
}

[ApiController]
[Route("api/v1/dashboard/reports")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.Reports)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class ReportsController(ReportService reports) : ControllerBase
{
    /// <summary>Booking counts for a clinic-local date range (default: the last 30 days, at most 366). <c>format=csv</c> downloads the series as UTF-8 CSV with a BOM.</summary>
    [HttpGet("bookings")]
    [RequirePermission(PermissionKeys.ReportsBookings)]
    [ProducesResponseType(typeof(BookingsReportDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Bookings(DateOnly? from, DateOnly? to, Guid? doctorId, ReportGroupBy? groupBy, string? format, CancellationToken ct)
    {
        var report = await reports.BookingsAsync(from, to, doctorId, groupBy ?? ReportGroupBy.Day, ct);
        return IsCsv(format) ? File(ReportService.ToCsv(report), "text/csv; charset=utf-8", "bookings.csv") : Ok(report);
    }

    /// <summary>Revenue: expected (Completed appointments) vs collected (Paid payments, online + cash), refunds and discounts.</summary>
    [HttpGet("revenue")]
    [RequirePermission(PermissionKeys.ReportsRevenue)]
    [ProducesResponseType(typeof(RevenueReportDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Revenue(DateOnly? from, DateOnly? to, Guid? doctorId, ReportGroupBy? groupBy, string? format, CancellationToken ct)
    {
        var report = await reports.RevenueAsync(from, to, doctorId, groupBy ?? ReportGroupBy.Day, ct);
        return IsCsv(format) ? File(ReportService.ToCsv(report), "text/csv; charset=utf-8", "revenue.csv") : Ok(report);
    }

    private static bool IsCsv(string? format) => string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);
}
