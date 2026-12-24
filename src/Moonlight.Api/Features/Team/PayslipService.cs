using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Attendance;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Team;

/// <summary>
/// Payroll: one payslip per person per month. The clinic records the month and never pays it from here: finalize, then
/// mark it paid with the day and the way. The base is the salary in force at the end of the month, bonuses and deductions
/// are lines with a reason, and the advance instalment is taken off at finalize and capped so the net never goes below
/// zero. The salaries expense is the payslip before advances (owner's decision 5), written when the payslip is marked
/// paid and voided when it is reopened; an advance is not an expense.
/// </summary>
public sealed class PayslipService(
    MoonlightDbContext db,
    DashboardScope scope,
    CurrentUser current,
    PermissionService permissions,
    TimeProvider clock,
    AttendanceService attendance,
    Features.Finance.ExpenseService expenses)
{
    // A paid payslip is money out in the cash close, so a line on it carries the same cap as every other amount there.
    private const decimal MaxAmountEgp = 1_000_000m;

    /// <summary>The days a month is divided into when one absent day's pay is suggested.</summary>
    private const decimal DaysInSalaryMonth = 30m;

    public async Task<PagedResult<PayslipDto>> ListAsync(
        Guid? staffMemberId,
        string? status,
        int? year,
        int? month,
        PageRequest page,
        CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var clinicId = scope.ClinicId;

        var query = db.Payslips.Where(p => p.ClinicId == clinicId);
        if (staffMemberId is { } id)
        {
            query = query.Where(p => p.StaffMemberId == id);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var parsed = ParseStatus(status);
            query = query.Where(p => p.Status == parsed);
        }

        if (year is { } y)
        {
            query = query.Where(p => p.PeriodYear == y);
        }

        if (month is { } m)
        {
            query = query.Where(p => p.PeriodMonth == m);
        }

        // The newest month first: payroll is read as this month and the one before it.
        var ordered = query
            .OrderByDescending(p => p.PeriodYear)
            .ThenByDescending(p => p.PeriodMonth)
            .ThenBy(p => p.StaffMemberId)
            .ThenBy(p => p.Id);

        return await ordered.ToPagedAsync(page, rows => ToDtosAsync(rows, ct), ct);
    }

    public async Task<PayslipDto> GetAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var payslip = await RequirePayslipAsync(id, ct);
        var dtos = await ToDtosAsync([payslip], ct);
        return dtos[0];
    }

    /// <summary>
    /// Open the month's draft. The base is the salary in force at the end of that month, copied so a later raise does not
    /// rewrite a month that was already recorded. One payslip per person per month.
    /// </summary>
    public async Task<PayslipDto> CreateAsync(CreatePayslipDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var clinicId = scope.ClinicId;
        var (todayYear, todayMonth) = await ClinicMonthAsync(ct);

        var errors = new ValidationErrors();
        if (request.StaffMemberId is null)
        {
            errors.Add("staffMemberId", "staffMemberId is required.");
        }

        var year = request.Year ?? todayYear;
        var month = request.Month ?? todayMonth;
        errors.Require(year is >= 2000 and <= 2100, "year", "year must be between 2000 and 2100.");
        errors.Require(month is >= 1 and <= 12, "month", "month must be between 1 and 12.");
        errors.RequireText(request.Notes, "notes", 1000, required: false);
        errors.ThrowIfAny();

        if (year > todayYear || (year == todayYear && month > todayMonth))
        {
            throw ApiException.Validation("month", "month cannot be after the current month.");
        }

        var staff = await RequireStaffAsync(request.StaffMemberId!.Value, ct);
        var exists = await db.Payslips.AnyAsync(
            p => p.ClinicId == clinicId && p.StaffMemberId == staff.Id && p.PeriodYear == year && p.PeriodMonth == month,
            ct);
        if (exists)
        {
            throw new ApiException(ErrorCodes.PayslipExists);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var payslip = new Payslip
        {
            ClinicId = clinicId,
            StaffMemberId = staff.Id,
            PeriodYear = year,
            PeriodMonth = month,
            BaseSalaryEgp = await SalaryInForceAsync(staff, year, month, ct),
            Status = PayslipStatus.Draft,
            Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            CreatedByUserId = current.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Payslips.Add(payslip);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinicId, current.Id, ClinicAudit.PayslipEntity, payslip.Id, "opened", now, after: Snapshot(payslip)));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Two requests opened the same month at once: the index let one in, the other gets the answer a repeat gets.
            throw new ApiException(ErrorCodes.PayslipExists);
        }

        return (await ToDtosAsync([payslip], ct))[0];
    }

    /// <summary>The note on a draft. The money on a draft moves through its lines, and only while it is a draft.</summary>
    public async Task<PayslipDto> UpdateAsync(Guid id, UpdatePayslipDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var payslip = await RequirePayslipAsync(id, ct);
        RequireDraft(payslip);

        new ValidationErrors().RequireText(request.Notes, "notes", 1000, required: false).ThrowIfAny();

        var before = Snapshot(payslip);
        var now = clock.GetUtcNow().UtcDateTime;
        payslip.Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        payslip.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            payslip.ClinicId, current.Id, ClinicAudit.PayslipEntity, payslip.Id, "updated", now, before, Snapshot(payslip)));

        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([payslip], ct))[0];
    }

    /// <summary>A bonus or a deduction on a draft, with the reason. Lateness and absence never add a line by themselves.</summary>
    public async Task<PayslipDto> AddLineAsync(Guid id, AddPayslipLineDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var payslip = await RequirePayslipAsync(id, ct);
        RequireDraft(payslip);

        var errors = new ValidationErrors();
        var kind = ParseKind(request.Kind);
        var amount = request.AmountEgp ?? 0m;
        errors.Require(amount > 0, "amountEgp", "amountEgp must be more than zero.");
        errors.Require(decimal.Round(amount, 2) == amount, "amountEgp", "amountEgp has at most two decimals.");
        errors.Require(amount <= MaxAmountEgp, "amountEgp", "amountEgp is too large.");
        errors.RequireText(request.Reason, "reason", 500);
        errors.ThrowIfAny();

        var now = clock.GetUtcNow().UtcDateTime;
        var line = new PayslipLine
        {
            ClinicId = payslip.ClinicId,
            PayslipId = payslip.Id,
            Kind = kind,
            AmountEgp = amount,
            Reason = request.Reason!.Trim(),
            CreatedByUserId = current.Id,
            CreatedAt = now,
        };
        db.PayslipLines.Add(line);
        payslip.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            payslip.ClinicId,
            current.Id,
            ClinicAudit.PayslipEntity,
            payslip.Id,
            kind == PayslipLineKind.Bonus ? "bonusAdded" : "deductionAdded",
            now,
            after: new { line.Kind, line.AmountEgp, line.Reason },
            reason: line.Reason));

        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([payslip], ct))[0];
    }

    /// <summary>Cancel a line on a draft with a reason. The row stays and the month's sums ignore it.</summary>
    public async Task<PayslipDto> CancelLineAsync(Guid id, Guid lineId, CancelPayslipLineDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var payslip = await RequirePayslipAsync(id, ct);
        RequireDraft(payslip);
        new ValidationErrors().RequireText(request.Reason, "reason", 500).ThrowIfAny();

        var line = await db.PayslipLines
            .FirstOrDefaultAsync(l => l.Id == lineId && l.PayslipId == payslip.Id && l.CancelledAt == null, ct)
            ?? throw ApiException.NotFound();

        var now = clock.GetUtcNow().UtcDateTime;
        line.CancelledAt = now;
        line.CancelledReason = request.Reason!.Trim();
        line.CancelledByUserId = current.Id;
        payslip.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            payslip.ClinicId,
            current.Id,
            ClinicAudit.PayslipEntity,
            payslip.Id,
            line.Kind == PayslipLineKind.Bonus ? "bonusCancelled" : "deductionCancelled",
            now,
            before: new { line.Kind, line.AmountEgp, line.Reason },
            reason: line.CancelledReason));

        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([payslip], ct))[0];
    }

    /// <summary>
    /// Close the month. The bonuses and deductions are summed, the salaries figure is base plus bonuses minus deductions,
    /// and the advance instalment is taken off that figure, capped so the net stays at zero or above; what does not fit
    /// stays owed and the next month takes it. Every instalment is a repayment row pointing at this payslip, and an
    /// advance paid back in full goes Closed.
    /// </summary>
    public async Task<PayslipDto> FinalizeAsync(Guid id, FinalizePayslipDto? request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var payslip = await RequirePayslipAsync(id, ct);

        // One money decision at a time for this person. The staff row is the lock, so two finalizes of the same month, two
        // months of the same person, and a cancel of one of their advances cannot read the same outstanding balance and
        // both write against it. The row version on the payslip refuses the second write if anything slips past.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM staff_members WHERE id = {payslip.StaffMemberId} FOR UPDATE", ct);
        await db.Entry(payslip).ReloadAsync(ct);
        RequireDraft(payslip);

        var lines = await db.PayslipLines
            .Where(l => l.PayslipId == payslip.Id && l.CancelledAt == null)
            .ToListAsync(ct);
        var bonuses = lines.Where(l => l.Kind == PayslipLineKind.Bonus).Sum(l => l.AmountEgp);
        var deductions = lines.Where(l => l.Kind == PayslipLineKind.Deduction).Sum(l => l.AmountEgp);
        var available = payslip.BaseSalaryEgp + bonuses - deductions;
        if (available < 0)
        {
            throw ApiException.Validation("deductions", "deductions cannot be more than the salary and its bonuses.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var today = await ClinicTodayAsync(ct);

        // Only the advances handed over by the end of that month: a payslip for November does not take from an advance
        // given in December.
        var monthEnd = new DateOnly(payslip.PeriodYear, payslip.PeriodMonth, 1).AddMonths(1).AddDays(-1);
        var advances = await db.StaffAdvances
            .Where(a => a.ClinicId == payslip.ClinicId
                && a.StaffMemberId == payslip.StaffMemberId
                && a.Status == AdvanceStatus.Open
                && a.GivenOn <= monthEnd)
            .OrderBy(a => a.GivenOn)
            .ThenBy(a => a.CreatedAt)
            .ThenBy(a => a.Id)
            .ToListAsync(ct);

        var repaid = await db.StaffAdvanceRepayments
            .Where(r => r.ClinicId == payslip.ClinicId && r.StaffMemberId == payslip.StaffMemberId && r.CancelledAt == null)
            .GroupBy(r => r.StaffAdvanceId)
            .Select(g => new { AdvanceId = g.Key, Total = g.Sum(r => r.AmountEgp) })
            .ToDictionaryAsync(g => g.AdvanceId, g => g.Total, ct);

        var outstandingTotal = advances.Sum(a => Math.Max(0m, a.AmountEgp - repaid.GetValueOrDefault(a.Id)));

        // Left out, the month takes as much as it can carry; given, the admin's figure is used and capped by what is owed
        // and by what the month can carry.
        var capacity = available;
        if (request?.AdvanceInstalmentEgp is { } wanted)
        {
            var errors = new ValidationErrors();
            errors.Require(wanted >= 0, "advanceInstalmentEgp", "advanceInstalmentEgp cannot be negative.");
            errors.Require(decimal.Round(wanted, 2) == wanted, "advanceInstalmentEgp", "advanceInstalmentEgp has at most two decimals.");
            errors.Require(wanted <= outstandingTotal, "advanceInstalmentEgp", "advanceInstalmentEgp is more than what is still owed.");
            errors.Require(wanted <= available, "advanceInstalmentEgp", "advanceInstalmentEgp would take the net below zero.");
            errors.ThrowIfAny();
            capacity = wanted;
        }

        var taken = 0m;
        foreach (var advance in advances)
        {
            if (capacity <= 0)
            {
                break;
            }

            var already = repaid.GetValueOrDefault(advance.Id);
            var outstanding = advance.AmountEgp - already;
            if (outstanding <= 0)
            {
                continue;
            }

            var instalment = Math.Min(outstanding, capacity);
            db.StaffAdvanceRepayments.Add(new StaffAdvanceRepayment
            {
                ClinicId = payslip.ClinicId,
                StaffMemberId = payslip.StaffMemberId,
                StaffAdvanceId = advance.Id,
                AmountEgp = instalment,
                PayslipId = payslip.Id,
                TakenOn = today,
                CreatedByUserId = current.Id,
                CreatedAt = now,
            });
            capacity -= instalment;
            taken += instalment;

            if (already + instalment >= advance.AmountEgp)
            {
                advance.Status = AdvanceStatus.Closed;
                advance.UpdatedAt = now;
            }
        }

        var before = Snapshot(payslip);
        payslip.BonusEgp = bonuses;
        payslip.DeductionEgp = deductions;
        payslip.AdvanceInstalmentEgp = taken;
        payslip.NetEgp = available - taken;
        payslip.Status = PayslipStatus.Finalized;
        payslip.FinalizedAt = now;
        payslip.FinalizedByUserId = current.Id;
        payslip.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            payslip.ClinicId, current.Id, ClinicAudit.PayslipEntity, payslip.Id, "finalized", now, before, Snapshot(payslip)));

        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(ct);
            throw new ApiException(ErrorCodes.PayslipNotDraft);
        }

        return (await ToDtosAsync([payslip], ct))[0];
    }

    /// <summary>
    /// Record that the money left: the clinic-local day and the way, cash or transfer. Nothing is paid from here, and no
    /// expense row is written yet: the salaries expense, linked by payslip, lands with the expenses PR.
    /// </summary>
    public async Task<PayslipDto> MarkPaidAsync(Guid id, MarkPayslipPaidDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var payslip = await RequirePayslipAsync(id, ct);

        // The salaries category the automatic expense goes into, created with the clinic's other defaults if this is the
        // first money row it has ever had. Read before the transaction opens: seeding writes, and a race on it would
        // abort the whole transaction instead of leaving the rows in place.
        var salaries = await expenses.RequireSalariesCategoryAsync(payslip.ClinicId, ct);

        // The same lock the finalize takes: paying and reopening the same month cannot interleave.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM staff_members WHERE id = {payslip.StaffMemberId} FOR UPDATE", ct);
        await db.Entry(payslip).ReloadAsync(ct);
        if (payslip.Status != PayslipStatus.Finalized)
        {
            throw new ApiException(ErrorCodes.PayslipNotFinalized);
        }

        var today = await ClinicTodayAsync(ct);
        var paidOn = request.PaidOn ?? today;
        var errors = new ValidationErrors();
        errors.Require(paidOn <= today.AddDays(1), "paidOn", "paidOn cannot be more than one day in the future.");
        var method = ParseMethod(request.Method);
        errors.ThrowIfAny();

        var before = Snapshot(payslip);
        var now = clock.GetUtcNow().UtcDateTime;
        payslip.PaidOn = paidOn;
        payslip.PaymentMethod = method;
        payslip.PaidAt = now;
        payslip.PaidByUserId = current.Id;
        payslip.Status = PayslipStatus.Paid;
        payslip.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            payslip.ClinicId, current.Id, ClinicAudit.PayslipEntity, payslip.Id, "paid", now, before, Snapshot(payslip)));

        // The month's salaries expense, in the same transaction as the payment: the payslip before advances, because an
        // advance is not an expense (it was money out the day it was handed over). The money-out view leaves this row out
        // of its expenses total, so the net below is not counted twice.
        var salaryExpense = new ClinicExpense
        {
            ClinicId = payslip.ClinicId,
            CategoryId = salaries.Id,
            AmountEgp = payslip.BaseSalaryEgp + payslip.BonusEgp - payslip.DeductionEgp,
            SpentOn = paidOn,
            Note = $"Payroll {payslip.PeriodYear}-{payslip.PeriodMonth:00}",
            PayslipId = payslip.Id,
            Status = ExpenseStatus.Recorded,
            CreatedByUserId = current.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ClinicExpenses.Add(salaryExpense);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            payslip.ClinicId,
            current.Id,
            ClinicAudit.ExpenseEntity,
            salaryExpense.Id,
            "recorded",
            now,
            after: new { salaryExpense.AmountEgp, salaryExpense.SpentOn, PayslipId = payslip.Id, CategoryId = salaries.Id }));

        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(ct);
            throw new ApiException(ErrorCodes.PayslipNotFinalized);
        }

        return (await ToDtosAsync([payslip], ct))[0];
    }

    /// <summary>
    /// Undo a finalized month with a reason. The instalments this payslip took stop counting, so the advances owe them
    /// again, and the payslip goes back to a draft with its lines untouched. The reason goes into the clinic audit.
    /// </summary>
    public async Task<PayslipDto> ReopenAsync(Guid id, ReopenPayslipDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var payslip = await RequirePayslipAsync(id, ct);
        new ValidationErrors().RequireText(request.Reason, "reason", 500).ThrowIfAny();

        // The same lock the finalize takes: two reopens, or a reopen racing a mark-paid, cannot both write.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM staff_members WHERE id = {payslip.StaffMemberId} FOR UPDATE", ct);
        await db.Entry(payslip).ReloadAsync(ct);
        if (payslip.Status == PayslipStatus.Draft)
        {
            throw new ApiException(ErrorCodes.PayslipNotFinalized);
        }

        var before = Snapshot(payslip);
        var now = clock.GetUtcNow().UtcDateTime;
        var reason = request.Reason!.Trim();

        var instalments = await db.StaffAdvanceRepayments
            .Where(r => r.PayslipId == payslip.Id && r.CancelledAt == null)
            .ToListAsync(ct);
        var instalmentIds = instalments.Select(r => r.Id).ToList();
        foreach (var instalment in instalments)
        {
            instalment.CancelledAt = now;
            instalment.CancelledReason = reason;
            instalment.CancelledByUserId = current.Id;
        }

        var advanceIds = instalments.Select(r => r.StaffAdvanceId).Distinct().ToList();
        if (advanceIds.Count > 0)
        {
            // What is still paid back on those advances once this payslip's instalments stop counting.
            var stillRepaid = await db.StaffAdvanceRepayments
                .Where(r => advanceIds.Contains(r.StaffAdvanceId) && r.CancelledAt == null && !instalmentIds.Contains(r.Id))
                .GroupBy(r => r.StaffAdvanceId)
                .Select(g => new { AdvanceId = g.Key, Total = g.Sum(r => r.AmountEgp) })
                .ToDictionaryAsync(g => g.AdvanceId, g => g.Total, ct);

            var advances = await db.StaffAdvances.Where(a => advanceIds.Contains(a.Id)).ToListAsync(ct);
            foreach (var advance in advances)
            {
                if (advance.Status == AdvanceStatus.Closed && stillRepaid.GetValueOrDefault(advance.Id) < advance.AmountEgp)
                {
                    advance.Status = AdvanceStatus.Open;
                    advance.UpdatedAt = now;
                }
            }
        }

        // The automatic salaries expense went with the payment: the month is not paid any more, so it stops counting.
        var salaryExpenses = await db.ClinicExpenses
            .Where(x => x.PayslipId == payslip.Id && x.Status == ExpenseStatus.Recorded)
            .ToListAsync(ct);
        foreach (var expense in salaryExpenses)
        {
            expense.Status = ExpenseStatus.Voided;
            expense.VoidedAt = now;
            expense.VoidedReason = reason.Length > 500 ? reason[..500] : reason;
            expense.VoidedByUserId = current.Id;
            expense.UpdatedAt = now;
            db.ClinicAuditLog.Add(ClinicAudit.Record(
                expense.ClinicId, current.Id, ClinicAudit.ExpenseEntity, expense.Id, "voided", now, null, null, reason));
        }

        payslip.Status = PayslipStatus.Draft;
        payslip.BonusEgp = 0m;
        payslip.DeductionEgp = 0m;
        payslip.AdvanceInstalmentEgp = 0m;
        payslip.NetEgp = 0m;
        payslip.FinalizedAt = null;
        payslip.FinalizedByUserId = null;
        payslip.PaidOn = null;
        payslip.PaymentMethod = null;
        payslip.PaidAt = null;
        payslip.PaidByUserId = null;
        payslip.ReopenedAt = now;
        payslip.ReopenedReason = reason;
        payslip.ReopenedByUserId = current.Id;
        payslip.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            payslip.ClinicId, current.Id, ClinicAudit.PayslipEntity, payslip.Id, "reopened", now, before, Snapshot(payslip), reason));

        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(ct);
            throw new ApiException(ErrorCodes.PayslipNotFinalized);
        }

        return (await ToDtosAsync([payslip], ct))[0];
    }

    /// <summary>
    /// What the month's attendance says, before any deduction is entered: days expected, days absent, minutes late and the
    /// deduction one day's pay per absent day would mean. A suggestion: the admin enters the line and the reason.
    /// </summary>
    public async Task<PayslipSuggestionDto> SuggestAsync(Guid staffMemberId, int? year, int? month, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var (todayYear, todayMonth) = await ClinicMonthAsync(ct);
        var y = year ?? todayYear;
        var m = month ?? todayMonth;
        var errors = new ValidationErrors();
        errors.Require(y is >= 2000 and <= 2100, "year", "year must be between 2000 and 2100.");
        errors.Require(m is >= 1 and <= 12, "month", "month must be between 1 and 12.");
        errors.ThrowIfAny();

        var staff = await RequireStaffAsync(staffMemberId, ct);
        var start = new DateOnly(y, m, 1);
        var end = start.AddMonths(1).AddDays(-1);
        var report = (await attendance.ReportForClinicAsync(start, end, staff.Id, ct)).Single();

        var baseSalary = await SalaryInForceAsync(staff, y, m, ct);
        var daily = decimal.Round(baseSalary / DaysInSalaryMonth, 2);
        var suggested = decimal.Round(daily * report.AbsentDays, 2);

        var scheduledDays = report.Days.Count(d => d.Scheduled);

        return new PayslipSuggestionDto(
            staff.Id,
            staff.FullName,
            y,
            m,
            baseSalary,
            scheduledDays,
            report.AbsentDays,
            report.LateMinutes,
            report.MinutesWorked,
            suggested,
            await OutstandingAsync(staff.Id, ct),
            // The dashboard words this itself; the sentence below is what an older client still shows.
            scheduledDays == 0 ? PayslipNoteCodes.NoSchedule : PayslipNoteCodes.Attendance,
            "A suggestion only: the deduction is entered by hand, with a reason.");
    }

    /// <summary>The printable payslip: a page the dashboard opens and prints (or saves as a PDF). Nothing is sent anywhere.</summary>
    public async Task<string> PrintAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var payslip = await RequirePayslipAsync(id, ct);
        var dto = (await ToDtosAsync([payslip], ct))[0];
        var clinic = await scope.RequireClinicAsync(ct);
        return PayslipPrint.Render(dto, clinic);
    }

    private async Task<IReadOnlyList<PayslipDto>> ToDtosAsync(IReadOnlyList<Payslip> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var payslipIds = rows.Select(r => r.Id).ToList();
        var staffIds = rows.Select(r => r.StaffMemberId).Distinct().ToList();

        var staff = await db.StaffMembers
            .Where(s => staffIds.Contains(s.Id))
            .Select(s => new StaffLabel(s.Id, s.FullName, s.JobTitle))
            .ToDictionaryAsync(s => s.Id, ct);

        var lines = await db.PayslipLines
            .Where(l => payslipIds.Contains(l.PayslipId))
            .OrderBy(l => l.CreatedAt)
            .ThenBy(l => l.Id)
            .ToListAsync(ct);

        var instalments = await db.StaffAdvanceRepayments
            .Where(r => r.PayslipId != null && payslipIds.Contains(r.PayslipId.Value) && r.CancelledAt == null)
            .OrderBy(r => r.TakenOn)
            .ThenBy(r => r.Id)
            .ToListAsync(ct);

        return rows
            .Select(p => ToDto(
                p,
                staff.GetValueOrDefault(p.StaffMemberId),
                lines.Where(l => l.PayslipId == p.Id).ToList(),
                instalments.Where(r => r.PayslipId == p.Id).ToList()))
            .ToList();
    }

    private static PayslipDto ToDto(
        Payslip payslip,
        StaffLabel? staff,
        List<PayslipLine> lines,
        List<StaffAdvanceRepayment> instalments)
    {
        return new PayslipDto(
            payslip.Id,
            payslip.StaffMemberId,
            staff?.FullName ?? "",
            staff?.JobTitle ?? "",
            payslip.PeriodYear,
            payslip.PeriodMonth,
            payslip.BaseSalaryEgp,
            payslip.BonusEgp,
            payslip.DeductionEgp,
            payslip.AdvanceInstalmentEgp,
            payslip.NetEgp,
            payslip.Status.ToString(),
            payslip.Notes,
            payslip.FinalizedAt,
            payslip.PaidOn,
            payslip.PaymentMethod?.ToString(),
            payslip.PaidAt,
            payslip.ReopenedAt,
            payslip.ReopenedReason,
            lines
                .Select(l => new PayslipLineDto(
                    l.Id,
                    l.Kind.ToString(),
                    l.AmountEgp,
                    l.Reason,
                    l.CreatedByUserId,
                    l.CreatedAt,
                    l.CancelledAt,
                    l.CancelledReason))
                .ToList(),
            instalments.Select(r => new PayslipInstalmentDto(r.StaffAdvanceId, r.AmountEgp, r.TakenOn)).ToList(),
            payslip.CreatedByUserId,
            payslip.CreatedAt);
    }

    /// <summary>The name and job title of the person a payslip belongs to.</summary>
    private sealed record StaffLabel(Guid Id, string FullName, string JobTitle);

    // The salary in force on the last day of that month: the newest row that started on or before it. A raise dated after
    // the month does not move a month that was already recorded.
    private async Task<decimal> SalaryInForceAsync(StaffMember staff, int year, int month, CancellationToken ct)
    {
        var monthEnd = new DateOnly(year, month, 1).AddMonths(1).AddDays(-1);
        var row = await db.StaffSalaryHistories
            .Where(h => h.StaffMemberId == staff.Id && h.EffectiveFrom <= monthEnd)
            .OrderByDescending(h => h.EffectiveFrom)
            .FirstOrDefaultAsync(ct);
        return row?.MonthlySalaryEgp ?? staff.MonthlySalaryEgp;
    }

    private async Task<decimal> OutstandingAsync(Guid staffMemberId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var given = await db.StaffAdvances
            .Where(a => a.ClinicId == clinicId && a.StaffMemberId == staffMemberId && a.Status != AdvanceStatus.Cancelled)
            .SumAsync(a => (decimal?)a.AmountEgp, ct) ?? 0m;
        var repaid = await db.StaffAdvanceRepayments
            .Where(r => r.ClinicId == clinicId && r.StaffMemberId == staffMemberId && r.CancelledAt == null)
            .SumAsync(r => (decimal?)r.AmountEgp, ct) ?? 0m;
        return Math.Max(0m, given - repaid);
    }

    // A record of another clinic is not found, never forbidden: the id must not tell anyone it exists.
    private async Task<Payslip> RequirePayslipAsync(Guid id, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        return await db.Payslips.FirstOrDefaultAsync(p => p.Id == id && p.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();
    }

    private async Task<StaffMember> RequireStaffAsync(Guid id, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        return await db.StaffMembers.FirstOrDefaultAsync(s => s.Id == id && s.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();
    }

    private static void RequireDraft(Payslip payslip)
    {
        if (payslip.Status != PayslipStatus.Draft)
        {
            throw new ApiException(ErrorCodes.PayslipNotDraft);
        }
    }

    private async Task<DateOnly> ClinicTodayAsync(CancellationToken ct)
    {
        var clinic = await scope.RequireClinicAsync(ct);
        var zone = ClinicTime.FindZone(clinic.Timezone);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, zone));
    }

    private async Task<(int Year, int Month)> ClinicMonthAsync(CancellationToken ct)
    {
        var today = await ClinicTodayAsync(ct);
        return (today.Year, today.Month);
    }

    private static PayslipStatus ParseStatus(string status) => status.Trim().ToLowerInvariant() switch
    {
        "draft" => PayslipStatus.Draft,
        "finalized" => PayslipStatus.Finalized,
        "paid" => PayslipStatus.Paid,
        _ => throw ApiException.Validation("status", "status must be Draft, Finalized or Paid."),
    };

    private static PayslipLineKind ParseKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "bonus" => PayslipLineKind.Bonus,
        "deduction" => PayslipLineKind.Deduction,
        _ => throw ApiException.Validation("kind", "kind must be Bonus or Deduction."),
    };

    private static PayslipPaymentMethod ParseMethod(string? method) => method?.Trim().ToLowerInvariant() switch
    {
        "cash" => PayslipPaymentMethod.Cash,
        "transfer" => PayslipPaymentMethod.Transfer,
        _ => throw ApiException.Validation("method", "method must be Cash or Transfer."),
    };

    // Only what the endpoints return: the audit is not a place to learn something the screen hides.
    private static object Snapshot(Payslip payslip) => new
    {
        payslip.StaffMemberId,
        payslip.PeriodYear,
        payslip.PeriodMonth,
        payslip.BaseSalaryEgp,
        payslip.BonusEgp,
        payslip.DeductionEgp,
        payslip.AdvanceInstalmentEgp,
        payslip.NetEgp,
        Status = payslip.Status.ToString(),
        payslip.PaidOn,
        PaymentMethod = payslip.PaymentMethod?.ToString(),
        payslip.ReopenedReason,
    };
}
