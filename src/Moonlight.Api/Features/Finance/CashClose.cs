using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Finance;

/// <summary>What the system expected on one business day, and the lines that make it up.</summary>
public sealed record CashCloseFiguresDto(
    DateOnly BusinessDate,
    decimal CashPaymentsEgp,
    decimal PlanCashEgp,
    decimal CashRefundsEgp,
    decimal ExpectedCashEgp,
    decimal InstaPayEgp,
    decimal WalletEgp,
    decimal MoneyOutEgp);

public sealed record CashCloseDto(
    Guid Id,
    DateOnly BusinessDate,
    decimal ExpectedCashEgp,
    decimal CountedCashEgp,
    decimal DifferenceEgp,
    decimal CashPaymentsEgp,
    decimal PlanCashEgp,
    decimal CashRefundsEgp,
    decimal InstaPayEgp,
    decimal WalletEgp,
    decimal MoneyOutEgp,
    string? Note,
    Guid ClosedByUserId,
    string? ClosedByName,
    DateTime ClosedAt,
    bool Superseded,
    DateTime? SupersededAt,
    string? ReopenReason,
    decimal ChangedAfterCloseEgp);

public sealed record CashCloseDayDto(
    DateOnly BusinessDate,
    CashCloseFiguresDto Figures,
    CashCloseDto? Close,
    IReadOnlyList<CashCloseDto> History);

public sealed record CashCloseInputDto(DateOnly? BusinessDate, decimal? CountedCashEgp, string? Note);

public sealed record CashCloseReopenDto(string? Reason);

/// <summary>
/// The day's cash box: what the system expected in the drawer, what the person closing counted, the difference, and the
/// history of the day. Cash is the only thing counted; InstaPay and wallet are expected-only lines. Money out is shown
/// beside the difference as information and never subtracted, because an expense has no payment method and the system
/// cannot know which drawer it left (Ahmed, Dec 22, 2026).
/// </summary>
public sealed class CashCloseService(
    MoonlightDbContext db,
    CurrentUser current,
    DashboardScope scope,
    PermissionService permissions,
    TimeProvider clock)
{
    private const int MaxHistoryDays = 366;

    // The counted cash column is numeric(10,2), like a payment's, so one bigger count would break the close with a 500.
    // This is a whole day's drawer, not one payment, so its cap is ten million: a day can hold several payments, and
    // stopping at one payment's million would leave a true count that nobody can close on (C5, Dec 24, 2026).
    private const decimal MaxCountedCashEgp = 10_000_000m;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<CashCloseDayDto> DayAsync(DateOnly? date, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.FinanceCashClose, ct);
        var clinic = await scope.RequireClinicAsync(ct);
        var zone = ClinicTime.FindZone(clinic.Timezone);
        var today = ClinicTime.LocalDate(Now, zone);
        var day = date ?? today;
        var figures = await FiguresAsync(day, zone, ct);
        var rows = await db.CashCloses.AsNoTracking()
            .Where(c => c.ClinicId == clinic.Id && c.BusinessDate == day)
            .OrderByDescending(c => c.ClosedAt).ThenBy(c => c.Id)
            .ToListAsync(ct);
        var names = await NamesAsync(rows, ct);
        var active = rows.FirstOrDefault(r => r.SupersededAt is null);
        return new CashCloseDayDto(
            day,
            figures,
            active is null ? null : ToDto(active, figures, names),
            rows.Select(r => ToDto(r, figures, names)).ToList());
    }

    public async Task<List<CashCloseDto>> HistoryAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.FinanceCashClose, ct);
        var clinic = await scope.RequireClinicAsync(ct);
        var zone = ClinicTime.FindZone(clinic.Timezone);
        var today = ClinicTime.LocalDate(Now, zone);
        var end = to ?? today;
        var start = from ?? end.AddDays(-29);
        new ValidationErrors()
            .Require(start <= end, "from", "from must be on or before to.")
            .Require(end.DayNumber - start.DayNumber + 1 <= MaxHistoryDays, "to", $"The range is at most {MaxHistoryDays} days.")
            .ThrowIfAny();

        var rows = await db.CashCloses.AsNoTracking()
            .Where(c => c.ClinicId == clinic.Id && c.BusinessDate >= start && c.BusinessDate <= end)
            .OrderByDescending(c => c.BusinessDate).ThenByDescending(c => c.ClosedAt).ThenBy(c => c.Id)
            .ToListAsync(ct);
        var names = await NamesAsync(rows, ct);
        var figuresByDay = new Dictionary<DateOnly, CashCloseFiguresDto>();
        foreach (var day in rows.Select(r => r.BusinessDate).Distinct())
        {
            figuresByDay[day] = await FiguresAsync(day, zone, ct);
        }

        return rows.Select(r => ToDto(r, figuresByDay[r.BusinessDate], names)).ToList();
    }

    public async Task<CashCloseDto> CloseAsync(CashCloseInputDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.FinanceCashClose, ct);
        var clinic = await scope.RequireClinicAsync(ct);
        var zone = ClinicTime.FindZone(clinic.Timezone);
        var today = ClinicTime.LocalDate(Now, zone);

        new ValidationErrors()
            .Require(request.BusinessDate is not null, "businessDate", "businessDate is required.")
            .Require(request.CountedCashEgp is not null, "countedCashEgp", "countedCashEgp is required.")
            .Require(request.CountedCashEgp is null or >= 0m, "countedCashEgp", "countedCashEgp cannot be negative.")
            .Require(request.CountedCashEgp is null or <= MaxCountedCashEgp, "countedCashEgp", "countedCashEgp is too large.")
            // A day that has not happened has nothing to count.
            .Require(request.BusinessDate is null || request.BusinessDate.Value <= today, "businessDate", "A day that has not happened yet cannot be closed.")
            .RequireText(request.Note, "note", 500, required: false)
            .ThrowIfAny();

        var day = request.BusinessDate!.Value;
        var counted = request.CountedCashEgp!.Value;
        var figures = await FiguresAsync(day, zone, ct);
        var now = Now;
        var row = new CashClose
        {
            ClinicId = clinic.Id,
            BusinessDate = day,
            ExpectedCashEgp = figures.ExpectedCashEgp,
            CountedCashEgp = counted,
            DifferenceEgp = counted - figures.ExpectedCashEgp,
            CashPaymentsEgp = figures.CashPaymentsEgp,
            PlanCashEgp = figures.PlanCashEgp,
            CashRefundsEgp = figures.CashRefundsEgp,
            InstaPayEgp = figures.InstaPayEgp,
            WalletEgp = figures.WalletEgp,
            MoneyOutEgp = figures.MoneyOutEgp,
            Note = Clean(request.Note),
            ClosedByUserId = current.Id,
            ClosedAt = now,
        };
        db.CashCloses.Add(row);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinic.Id,
            current.Id,
            ClinicAudit.CashCloseEntity,
            row.Id,
            ClinicAudit.CashCloseClosedAction,
            now,
            null,
            new { day, expected = row.ExpectedCashEgp, counted = row.CountedCashEgp, difference = row.DifferenceEgp }));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (IsDuplicateDay(exception))
        {
            // The partial unique index is the rule: a second close of the same day is a 409, never a second row.
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "This day is already closed. Reopen it first to count it again.",
                "أُغلق هذا اليوم بالفعل. أعد فتحه أولًا لإعادة العد.");
        }

        return ToDto(row, figures, await NamesAsync([row], ct));
    }

    public async Task<CashCloseDto> ReopenAsync(Guid id, CashCloseReopenDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.FinanceCashClose, ct);
        var clinic = await scope.RequireClinicAsync(ct);
        if (!scope.IsClinicAdmin)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        var row = await db.CashCloses
            .FirstOrDefaultAsync(c => c.Id == id && c.ClinicId == clinic.Id && c.SupersededAt == null, ct)
            ?? throw ApiException.NotFound();

        new ValidationErrors().RequireText(request.Reason, "reason", 500).ThrowIfAny();
        var reason = request.Reason!.Trim();
        var now = Now;
        row.SupersededAt = now;
        row.SupersededByUserId = current.Id;
        row.ReopenReason = reason;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinic.Id,
            current.Id,
            ClinicAudit.CashCloseEntity,
            row.Id,
            ClinicAudit.CashCloseReopenedAction,
            now,
            new { day = row.BusinessDate, expected = row.ExpectedCashEgp, counted = row.CountedCashEgp, difference = row.DifferenceEgp },
            null,
            reason));
        await db.SaveChangesAsync(ct);

        var zone = ClinicTime.FindZone(clinic.Timezone);
        return ToDto(row, await FiguresAsync(row.BusinessDate, zone, ct), await NamesAsync([row], ct));
    }

    // What the system expected on one clinic-local day: cash in from the desk and from plan installments, less the cash
    // given back that day. The day is bounded by the clinic's own midnight, not the server's.
    private async Task<CashCloseFiguresDto> FiguresAsync(DateOnly day, TimeZoneInfo zone, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        // The same day bounds the revenue report uses, so the two figures cannot disagree by a minute at either end.
        var (start, end) = ClinicTime.DayRangeUtc(day, day, zone);

        var desk = await db.Payments.AsNoTracking()
            .Where(p => p.ClinicId == clinicId
                && (p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunded || p.Status == PaymentStatus.Refunding)
                && p.PaidAt >= start && p.PaidAt < end)
            .GroupBy(p => p.Method)
            .Select(g => new { Method = g.Key, Total = g.Sum(p => p.AmountEgp) })
            .ToListAsync(ct);

        var plans = await db.TreatmentPlanPayments.AsNoTracking()
            .Where(p => p.ClinicId == clinicId && p.Status == PlanPaymentStatus.Recorded && p.PaidOn == day)
            .GroupBy(p => p.Method)
            .Select(g => new { Method = g.Key, Total = g.Sum(p => p.AmountEgp) })
            .ToListAsync(ct);

        var refunds = await db.PaymentRefunds.AsNoTracking()
            .Where(r => r.ClinicId == clinicId && r.Method == PaymentMethod.Cash && r.CreatedAt >= start && r.CreatedAt < end)
            .SumAsync(r => (decimal?)r.AmountEgp, ct) ?? 0m;

        var cashPayments = desk.Where(d => d.Method == PaymentMethod.Cash).Sum(d => d.Total);
        var planCash = plans.Where(p => p.Method == PlanPaymentMethod.Cash).Sum(p => p.Total);
        var instaPay = desk.Where(d => d.Method == PaymentMethod.InstaPay).Sum(d => d.Total)
            + plans.Where(p => p.Method == PlanPaymentMethod.InstaPay).Sum(p => p.Total);
        var wallet = desk.Where(d => d.Method == PaymentMethod.Wallet).Sum(d => d.Total)
            + plans.Where(p => p.Method == PlanPaymentMethod.Wallet).Sum(p => p.Total);

        return new CashCloseFiguresDto(
            day,
            cashPayments,
            planCash,
            refunds,
            cashPayments + planCash - refunds,
            instaPay,
            wallet,
            await MoneyOutAsync(day, ct));
    }

    // The day's money out, by the same rules the money-out view uses: recorded expenses (the automatic salaries row
    // excluded, because the payslip's net already counts it), advances that were not cancelled, and paid payslips.
    private async Task<decimal> MoneyOutAsync(DateOnly day, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var expenses = await db.ClinicExpenses.AsNoTracking()
            .Where(x => x.ClinicId == clinicId && x.Status == ExpenseStatus.Recorded && x.PayslipId == null && x.SpentOn == day)
            .SumAsync(x => (decimal?)x.AmountEgp, ct) ?? 0m;
        var advances = await db.StaffAdvances.AsNoTracking()
            .Where(a => a.ClinicId == clinicId && a.Status != AdvanceStatus.Cancelled && a.GivenOn == day)
            .SumAsync(a => (decimal?)a.AmountEgp, ct) ?? 0m;
        var payslips = await db.Payslips.AsNoTracking()
            .Where(p => p.ClinicId == clinicId && p.Status == PayslipStatus.Paid && p.PaidOn == day)
            .SumAsync(p => (decimal?)p.NetEgp, ct) ?? 0m;
        return expenses + advances + payslips;
    }

    private async Task<Dictionary<Guid, string?>> NamesAsync(IReadOnlyCollection<CashClose> rows, CancellationToken ct)
    {
        var ids = rows.SelectMany(r => new[] { (Guid?)r.ClosedByUserId, r.SupersededByUserId })
            .Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        return ids.Count == 0
            ? []
            : await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
    }

    private static CashCloseDto ToDto(CashClose row, CashCloseFiguresDto figures, Dictionary<Guid, string?> names) => new(
        row.Id,
        row.BusinessDate,
        row.ExpectedCashEgp,
        row.CountedCashEgp,
        row.DifferenceEgp,
        row.CashPaymentsEgp,
        row.PlanCashEgp,
        row.CashRefundsEgp,
        row.InstaPayEgp,
        row.WalletEgp,
        row.MoneyOutEgp,
        row.Note,
        row.ClosedByUserId,
        names.GetValueOrDefault(row.ClosedByUserId),
        row.ClosedAt,
        row.SupersededAt is not null,
        row.SupersededAt,
        row.ReopenReason,
        // Money recorded or given back after the close: the close itself never moves, the difference is reported beside it.
        figures.ExpectedCashEgp - row.ExpectedCashEgp);

    private static bool IsDuplicateDay(DbUpdateException exception) =>
        exception.InnerException is Npgsql.PostgresException { SqlState: "23505" } postgres
        && postgres.ConstraintName == "ux_cash_closes_clinic_day";

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

[ApiController]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.CashClose)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardCashCloseController(CashCloseService cashClose) : ControllerBase
{
    /// <summary>The day's expected cash, the close if there is one, and the day's history.</summary>
    [HttpGet("api/v1/dashboard/finance/cash-close")]
    [RequirePermission(PermissionKeys.FinanceCashClose)]
    [ProducesResponseType(typeof(CashCloseDayDto), StatusCodes.Status200OK)]
    public Task<CashCloseDayDto> Day([FromQuery] DateOnly? date, CancellationToken ct) => cashClose.DayAsync(date, ct);

    /// <summary>Close a day: the counted cash against what the system expected.</summary>
    [HttpPost("api/v1/dashboard/finance/cash-close")]
    [RequirePermission(PermissionKeys.FinanceCashClose)]
    [ProducesResponseType(typeof(CashCloseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Close(CashCloseInputDto request, CancellationToken ct)
    {
        var created = await cashClose.CloseAsync(request, ct);
        return Created($"/api/v1/dashboard/finance/cash-close/{created.Id}", created);
    }

    /// <summary>The clinic's closes, newest day first, with the superseded ones kept.</summary>
    [HttpGet("api/v1/dashboard/finance/cash-close/history")]
    [RequirePermission(PermissionKeys.FinanceCashClose)]
    [ProducesResponseType(typeof(List<CashCloseDto>), StatusCodes.Status200OK)]
    public Task<List<CashCloseDto>> History([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, CancellationToken ct) =>
        cashClose.HistoryAsync(from, to, ct);

    /// <summary>Open a closed day again: the clinic admin's own call, with a reason. The old row stays in the history.</summary>
    [HttpPost("api/v1/dashboard/finance/cash-close/{id:guid}/reopen")]
    [RequirePermission(PermissionKeys.FinanceCashClose)]
    [ProducesResponseType(typeof(CashCloseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<CashCloseDto> Reopen(Guid id, CashCloseReopenDto request, CancellationToken ct) => cashClose.ReopenAsync(id, request, ct);
}
