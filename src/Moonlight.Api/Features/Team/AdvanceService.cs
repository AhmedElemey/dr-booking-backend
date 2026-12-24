using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Team;

/// <summary>
/// Advances: money handed to someone on the team before it was earned. An advance is not an expense and this service
/// writes no expense row; it is a cash movement that the cash report reads on the day it was given. Instalments are
/// written by payroll, so the balance here is what is left of the amount after the instalments already taken.
/// </summary>
public sealed class AdvanceService(MoonlightDbContext db, DashboardScope scope, CurrentUser current, PermissionService permissions, Language lang, TimeProvider clock)
{
    // The cash close counts an advance as money out of the drawer, so it carries the same cap as every other amount there.
    private const decimal MaxAmountEgp = 1_000_000m;

    // Amounts in a sentence read the same whatever the request's culture is set to: two decimals at most, no separators.
    private static string Money(decimal amount) => amount.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    public async Task<PagedResult<AdvanceDto>> ListAsync(
        Guid? staffMemberId,
        string? status,
        DateOnly? from,
        DateOnly? to,
        PageRequest page,
        CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var clinicId = scope.ClinicId;

        var query = db.StaffAdvances.Where(a => a.ClinicId == clinicId);
        if (staffMemberId is { } id)
        {
            query = query.Where(a => a.StaffMemberId == id);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var parsed = ParseStatus(status);
            query = query.Where(a => a.Status == parsed);
        }

        if (from is { } fromDate)
        {
            query = query.Where(a => a.GivenOn >= fromDate);
        }

        if (to is { } toDate)
        {
            query = query.Where(a => a.GivenOn <= toDate);
        }

        // Newest money first: the list is read as what did we hand out lately.
        var ordered = query
            .OrderByDescending(a => a.GivenOn)
            .ThenByDescending(a => a.CreatedAt)
            .ThenBy(a => a.Id);

        return await ordered.ToPagedAsync(page, rows => ToDtosAsync(rows, ct), ct);
    }

    public async Task<AdvanceDto> GetAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var advance = await RequireAdvanceAsync(id, ct);
        var dtos = await ToDtosAsync([advance], ct);
        return dtos[0];
    }

    public async Task<AdvanceDto> CreateAsync(CreateAdvanceDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var clinicId = scope.ClinicId;
        var today = await ClinicTodayAsync(ct);

        var errors = new ValidationErrors();
        if (request.StaffMemberId is null)
        {
            errors.Add("staffMemberId", "staffMemberId is required.");
        }

        var amount = request.AmountEgp ?? 0m;
        errors.Require(amount > 0, "amountEgp", "amountEgp must be more than zero.");
        errors.Require(decimal.Round(amount, 2) == amount, "amountEgp", "amountEgp has at most two decimals.");
        errors.Require(amount <= MaxAmountEgp, "amountEgp", "amountEgp is too large.");
        errors.RequireText(request.Reason, "reason", 500, required: false);
        var givenOn = request.GivenOn ?? today;
        errors.Require(givenOn <= today.AddDays(1), "givenOn", "givenOn cannot be more than one day in the future.");
        errors.ThrowIfAny();

        var staff = await RequireStaffAsync(request.StaffMemberId!.Value, ct);
        if (staff.Status != StaffStatus.Active)
        {
            throw ApiException.Validation("staffMemberId", "staffMemberId must be someone still on the team.");
        }

        // A hand-out is capped at one month's salary (Ahmed, Dec 20, 2026): an advance is the money earned next month,
        // handed over early, so more than a month of it is a loan the clinic never agreed to. A salary of zero means the
        // clinic never set one, and then there is nothing to cap against.
        if (staff.MonthlySalaryEgp > 0m && amount > staff.MonthlySalaryEgp)
        {
            throw new ApiException(
                ErrorCodes.AdvanceExceedsSalary,
                detail: lang.Pick(
                    $"السلفة {Money(amount)} جنيه أكبر من المرتب الشهري {Money(staff.MonthlySalaryEgp)} جنيه. قلّل المبلغ، أو عدّل المرتب أولًا.",
                    $"The advance ({Money(amount)} EGP) is more than the monthly salary ({Money(staff.MonthlySalaryEgp)} EGP). Lower the amount, or update the salary first."),
                extensions: new Dictionary<string, object?>
                {
                    ["amountEgp"] = amount,
                    ["monthlySalaryEgp"] = staff.MonthlySalaryEgp,
                });
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var advance = new StaffAdvance
        {
            ClinicId = clinicId,
            StaffMemberId = staff.Id,
            AmountEgp = amount,
            GivenOn = givenOn,
            Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            Status = AdvanceStatus.Open,
            CreatedByUserId = current.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.StaffAdvances.Add(advance);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinicId, current.Id, ClinicAudit.AdvanceEntity, advance.Id, "given", now, after: Snapshot(advance, staff.FullName)));

        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([advance], ct))[0];
    }

    /// <summary>
    /// Undo an advance: the money came back, or the owner wrote it off. It stops counting as money out, and the reason
    /// goes into the clinic audit. An advance that instalments have already been taken off cannot be cancelled, because
    /// the money is partly back through payslips.
    /// </summary>
    public async Task<AdvanceDto> CancelAsync(Guid id, CancelAdvanceDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var advance = await RequireAdvanceAsync(id, ct);
        var staff = await RequireStaffAsync(advance.StaffMemberId, ct);

        // The same lock payroll takes: cancelling an advance and finalizing a payslip for the same person cannot interleave.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM staff_members WHERE id = {advance.StaffMemberId} FOR UPDATE", ct);
        await db.Entry(advance).ReloadAsync(ct);

        new ValidationErrors().RequireText(request.Reason, "reason", 500).ThrowIfAny();

        if (advance.Status != AdvanceStatus.Open)
        {
            throw new ApiException(ErrorCodes.AdvanceNotOpen);
        }

        var repaid = await db.StaffAdvanceRepayments
            .Where(r => r.StaffAdvanceId == advance.Id && r.CancelledAt == null)
            .SumAsync(r => (decimal?)r.AmountEgp, ct) ?? 0m;
        if (repaid > 0)
        {
            throw new ApiException(ErrorCodes.AdvanceHasRepayments);
        }

        var before = Snapshot(advance, staff.FullName);
        var now = clock.GetUtcNow().UtcDateTime;
        advance.Status = AdvanceStatus.Cancelled;
        advance.CancelledAt = now;
        advance.CancelledReason = request.Reason!.Trim();
        advance.CancelledByUserId = current.Id;
        advance.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            advance.ClinicId,
            current.Id,
            ClinicAudit.AdvanceEntity,
            advance.Id,
            "cancelled",
            now,
            before,
            Snapshot(advance, staff.FullName),
            advance.CancelledReason));

        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Somebody else changed this advance first (cancelled it, or payroll closed it): it is no longer open.
            await transaction.RollbackAsync(ct);
            throw new ApiException(ErrorCodes.AdvanceNotOpen);
        }

        return (await ToDtosAsync([advance], ct))[0];
    }

    /// <summary>Everyone still owing the clinic, with what is left of their advances. Cancelled and fully paid ones do not appear.</summary>
    public async Task<List<AdvanceBalanceDto>> BalancesAsync(CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var clinicId = scope.ClinicId;

        var given = await db.StaffAdvances
            .Where(a => a.ClinicId == clinicId && a.Status != AdvanceStatus.Cancelled)
            .GroupBy(a => a.StaffMemberId)
            .Select(g => new { StaffMemberId = g.Key, Total = g.Sum(a => a.AmountEgp) })
            .ToListAsync(ct);

        var repaid = await db.StaffAdvanceRepayments
            .Where(r => r.ClinicId == clinicId && r.CancelledAt == null)
            .GroupBy(r => r.StaffMemberId)
            .Select(g => new { StaffMemberId = g.Key, Total = g.Sum(r => r.AmountEgp) })
            .ToListAsync(ct);

        var repaidByStaff = repaid.ToDictionary(r => r.StaffMemberId, r => r.Total);
        var owing = given
            .Select(g => new { g.StaffMemberId, Outstanding = g.Total - repaidByStaff.GetValueOrDefault(g.StaffMemberId) })
            .Where(g => g.Outstanding > 0)
            .ToList();
        if (owing.Count == 0)
        {
            return [];
        }

        var ids = owing.Select(o => o.StaffMemberId).ToList();
        var staff = await db.StaffMembers
            .Where(s => s.ClinicId == clinicId && ids.Contains(s.Id))
            .Select(s => new { s.Id, s.FullName, s.Status })
            .ToListAsync(ct);
        var byId = staff.ToDictionary(s => s.Id);

        return owing
            .Where(o => byId.ContainsKey(o.StaffMemberId))
            .Select(o => new AdvanceBalanceDto(
                o.StaffMemberId,
                byId[o.StaffMemberId].FullName,
                byId[o.StaffMemberId].Status.ToString(),
                o.Outstanding))
            .OrderByDescending(b => b.OutstandingEgp)
            .ThenBy(b => b.StaffName, StringComparer.CurrentCulture)
            .ToList();
    }

    private async Task<IReadOnlyList<AdvanceDto>> ToDtosAsync(IReadOnlyList<StaffAdvance> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var advanceIds = rows.Select(r => r.Id).ToList();
        var staffIds = rows.Select(r => r.StaffMemberId).Distinct().ToList();

        var names = await db.StaffMembers
            .Where(s => staffIds.Contains(s.Id))
            .Select(s => new { s.Id, s.FullName })
            .ToDictionaryAsync(s => s.Id, s => s.FullName, ct);

        var repaid = await db.StaffAdvanceRepayments
            .Where(r => advanceIds.Contains(r.StaffAdvanceId) && r.CancelledAt == null)
            .GroupBy(r => r.StaffAdvanceId)
            .Select(g => new { AdvanceId = g.Key, Total = g.Sum(r => r.AmountEgp) })
            .ToDictionaryAsync(g => g.AdvanceId, g => g.Total, ct);

        return rows
            .Select(a => ToDto(a, names.GetValueOrDefault(a.StaffMemberId, ""), repaid.GetValueOrDefault(a.Id)))
            .ToList();
    }

    // A record of another clinic is not found, never forbidden: the id must not tell anyone it exists.
    private async Task<StaffAdvance> RequireAdvanceAsync(Guid id, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        return await db.StaffAdvances.FirstOrDefaultAsync(a => a.Id == id && a.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();
    }

    private async Task<StaffMember> RequireStaffAsync(Guid id, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        return await db.StaffMembers.FirstOrDefaultAsync(s => s.Id == id && s.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();
    }

    private async Task<DateOnly> ClinicTodayAsync(CancellationToken ct)
    {
        var clinic = await scope.RequireClinicAsync(ct);
        var zone = ClinicTime.FindZone(clinic.Timezone);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, zone));
    }

    private static AdvanceStatus ParseStatus(string status) => status.Trim().ToLowerInvariant() switch
    {
        "open" => AdvanceStatus.Open,
        "closed" => AdvanceStatus.Closed,
        "cancelled" => AdvanceStatus.Cancelled,
        _ => throw ApiException.Validation("status", "status must be Open, Closed or Cancelled."),
    };

    // Only what the endpoints return: the audit is not a place to learn something the screen hides.
    private static object Snapshot(StaffAdvance advance, string staffName) => new
    {
        advance.StaffMemberId,
        StaffName = staffName,
        advance.AmountEgp,
        advance.GivenOn,
        advance.Reason,
        Status = advance.Status.ToString(),
        advance.CancelledReason,
    };

    private static AdvanceDto ToDto(StaffAdvance advance, string staffName, decimal repaid) => new(
        advance.Id,
        advance.StaffMemberId,
        staffName,
        advance.AmountEgp,
        advance.GivenOn,
        advance.Reason,
        advance.Status.ToString(),
        repaid,
        advance.AmountEgp - repaid,
        advance.CancelledAt,
        advance.CancelledReason,
        advance.CreatedByUserId,
        advance.CreatedAt);
}
