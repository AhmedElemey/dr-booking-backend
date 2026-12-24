using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Records;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Api.Features.Finance;

/// <summary>
/// Expenses, and the money-out view built on them. What the clinic spent is a row with a category, a day and an amount;
/// a mistake is voided with a reason, never deleted. Payroll writes the one automatic row (the salaries expense of a paid
/// payslip), and the money-out view leaves those rows out of the expenses total because the payslip's own net already
/// counts that money. An advance is not an expense either: it is money out on the day it was handed over.
/// </summary>
public sealed class ExpenseService(
    MoonlightDbContext db,
    DashboardScope scope,
    CurrentUser current,
    PermissionService permissions,
    IRecordFileStorage storage,
    IOptions<StorageOptions> storageOptions,
    TimeProvider clock)
{
    // The cash close stores the day's expenses in numeric(10,2), so one legal expense above a million could break the
    // close the same way a payment did. The platform's one money cap applies here too (C5, Dec 24, 2026).
    private const decimal MaxAmountEgp = 1_000_000m;

    /// <summary>A receipt is a photo or a scan of a paper: the same 10 MB the patient files allow.</summary>
    public const int MaxReceiptBytes = 10 * 1024 * 1024;

    /// <summary>What every clinic starts with, in the owner's words (decision 14). Only salaries is the system one.</summary>
    private static readonly (string Name, bool IsSystem)[] DefaultCategories =
    [
        ("إيجار", false),
        ("خامات", false),
        ("مرتبات", true),
        ("صيانة", false),
        ("أخرى", false),
    ];

    public async Task<PagedResult<ExpenseDto>> ListAsync(
        DateOnly? from,
        DateOnly? to,
        Guid? categoryId,
        string? status,
        PageRequest page,
        CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ExpensesView, ct);
        var clinicId = scope.ClinicId;

        var query = db.ClinicExpenses.Where(x => x.ClinicId == clinicId);
        if (from is { } fromDate)
        {
            query = query.Where(x => x.SpentOn >= fromDate);
        }

        if (to is { } toDate)
        {
            query = query.Where(x => x.SpentOn <= toDate);
        }

        if (categoryId is { } id)
        {
            query = query.Where(x => x.CategoryId == id);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var parsed = ParseStatus(status);
            query = query.Where(x => x.Status == parsed);
        }

        // Newest spending first: the screen is read as what did we spend lately.
        var ordered = query
            .OrderByDescending(x => x.SpentOn)
            .ThenByDescending(x => x.CreatedAt)
            .ThenBy(x => x.Id);

        return await ordered.ToPagedAsync(page, rows => ToDtosAsync(rows, ct), ct);
    }

    public async Task<ExpenseDto> GetAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ExpensesView, ct);
        var expense = await RequireExpenseAsync(id, ct);
        return (await ToDtosAsync([expense], ct))[0];
    }

    public async Task<ExpenseDto> CreateAsync(CreateExpenseDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ExpensesEdit, ct);
        var clinicId = scope.ClinicId;
        var today = await ClinicTodayAsync(ct);
        await EnsureCategoriesAsync(clinicId, ct);

        var errors = new ValidationErrors();
        if (request.CategoryId is null)
        {
            errors.Add("categoryId", "categoryId is required.");
        }

        var amount = request.AmountEgp ?? 0m;
        errors.Require(amount > 0, "amountEgp", "amountEgp must be more than zero.");
        errors.Require(decimal.Round(amount, 2) == amount, "amountEgp", "amountEgp has at most two decimals.");
        errors.Require(amount <= MaxAmountEgp, "amountEgp", "amountEgp is too large.");
        errors.RequireText(request.Note, "note", 500, required: false);
        var spentOn = request.SpentOn ?? today;
        errors.Require(spentOn <= today.AddDays(1), "spentOn", "spentOn cannot be more than one day in the future.");
        errors.ThrowIfAny();

        var category = await db.ClinicExpenseCategories
            .FirstOrDefaultAsync(c => c.Id == request.CategoryId!.Value && c.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();

        // The salaries row is payroll's: a hand-written one would count the same month twice.
        if (category.IsSystem)
        {
            throw ApiException.Validation("categoryId", "Salaries are recorded by payroll when a payslip is marked paid.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var expense = new ClinicExpense
        {
            ClinicId = clinicId,
            CategoryId = category.Id,
            AmountEgp = amount,
            SpentOn = spentOn,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            Status = ExpenseStatus.Recorded,
            CreatedByUserId = current.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ClinicExpenses.Add(expense);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinicId, current.Id, ClinicAudit.ExpenseEntity, expense.Id, "recorded", now, after: Snapshot(expense, category.Name)));

        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([expense], ct))[0];
    }

    /// <summary>
    /// Undo an expense: it was recorded by mistake, or the money came back. Needs a reason, writes it to the clinic audit,
    /// and takes the row out of money out. The automatic salaries row is not voided here: reopening the payslip is what
    /// undoes it, because the payslip is the record that made it.
    /// </summary>
    public async Task<ExpenseDto> VoidAsync(Guid id, VoidExpenseDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ExpensesEdit, ct);
        var expense = await RequireExpenseAsync(id, ct);
        new ValidationErrors().RequireText(request.Reason, "reason", 500).ThrowIfAny();

        if (expense.Status != ExpenseStatus.Recorded)
        {
            throw new ApiException(ErrorCodes.InvalidTransition, "This expense is already voided.", "هذا المصروف ملغى بالفعل.");
        }

        if (expense.PayslipId is not null)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "This expense belongs to a payslip: reopen the payslip instead.",
                "هذا المصروف تابع لكشف مرتب. أعد فتح كشف المرتب بدلًا من ذلك.");
        }

        var category = await db.ClinicExpenseCategories.FirstAsync(c => c.Id == expense.CategoryId, ct);
        var before = Snapshot(expense, category.Name);
        var now = clock.GetUtcNow().UtcDateTime;
        expense.Status = ExpenseStatus.Voided;
        expense.VoidedAt = now;
        expense.VoidedReason = request.Reason!.Trim();
        expense.VoidedByUserId = current.Id;
        expense.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            expense.ClinicId,
            current.Id,
            ClinicAudit.ExpenseEntity,
            expense.Id,
            "voided",
            now,
            before,
            Snapshot(expense, category.Name),
            expense.VoidedReason));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ApiException(ErrorCodes.InvalidTransition, "This expense is already voided.", "هذا المصروف ملغى بالفعل.");
        }

        return (await ToDtosAsync([expense], ct))[0];
    }

    /// <summary>The clinic's categories, with the five it starts with created the first time they are read.</summary>
    public async Task<List<ExpenseCategoryDto>> CategoriesAsync(CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ExpensesView, ct);
        var categories = await EnsureCategoriesAsync(scope.ClinicId, ct);
        return categories
            .OrderByDescending(c => c.IsSystem)
            .ThenBy(c => c.CreatedAt)
            .ThenBy(c => c.Name, StringComparer.CurrentCulture)
            .Select(c => new ExpenseCategoryDto(c.Id, c.Name, c.IsSystem))
            .ToList();
    }

    public async Task<ExpenseCategoryDto> CreateCategoryAsync(CreateExpenseCategoryDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ExpensesEdit, ct);
        var clinicId = scope.ClinicId;
        await EnsureCategoriesAsync(clinicId, ct);

        new ValidationErrors().RequireText(request.Name, "name", 60).ThrowIfAny();
        var name = request.Name!.Trim();

        var taken = await db.ClinicExpenseCategories
            .AnyAsync(c => c.ClinicId == clinicId && c.Name.ToLower() == name.ToLower(), ct);
        if (taken)
        {
            throw new ApiException(ErrorCodes.ExpenseCategoryExists);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var category = new ClinicExpenseCategory
        {
            ClinicId = clinicId,
            Name = name,
            IsSystem = false,
            CreatedByUserId = current.Id,
            CreatedAt = now,
        };
        db.ClinicExpenseCategories.Add(category);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinicId, current.Id, ClinicAudit.ExpenseCategoryEntity, category.Id, "added", now, after: new { category.Name }));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two admins added the same name at the same moment: the second one is the duplicate, not a failure.
            throw new ApiException(ErrorCodes.ExpenseCategoryExists);
        }

        return new ExpenseCategoryDto(category.Id, category.Name, category.IsSystem);
    }

    /// <summary>
    /// Money out over a range, by month and by type. Advances count on the day they were handed over (a cancelled one
    /// never does), payslips on the day they were marked paid and by their net, and expenses on the day they were spent
    /// without the automatic salaries rows, because the payslip's net is already the salaries money.
    /// </summary>
    public async Task<MoneyOutDto> MoneyOutAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ExpensesView, ct);
        var clinicId = scope.ClinicId;
        var today = await ClinicTodayAsync(ct);
        var start = from ?? new DateOnly(today.Year, today.Month, 1);
        var end = to ?? today;
        new ValidationErrors()
            .Require(start <= end, "from", "from must be on or before to.")
            // A month is a line in the answer, so an open-ended range would build an answer nobody can read.
            .Require(start.AddMonths(24) > end, "to", "the range is at most 24 months.")
            .ThrowIfAny();

        var advances = await db.StaffAdvances
            .Where(a => a.ClinicId == clinicId && a.Status != AdvanceStatus.Cancelled && a.GivenOn >= start && a.GivenOn <= end)
            .GroupBy(a => a.GivenOn)
            .Select(g => new { Day = g.Key, Total = g.Sum(a => a.AmountEgp), Count = g.Count() })
            .ToListAsync(ct);

        var payslips = await db.Payslips
            .Where(p => p.ClinicId == clinicId
                && p.Status == PayslipStatus.Paid
                && p.PaidOn != null
                && p.PaidOn >= start
                && p.PaidOn <= end)
            .GroupBy(p => p.PaidOn)
            .Select(g => new { Day = g.Key, Total = g.Sum(p => p.NetEgp), Count = g.Count() })
            .ToListAsync(ct);

        var expenses = await db.ClinicExpenses
            .Where(x => x.ClinicId == clinicId
                && x.Status == ExpenseStatus.Recorded
                && x.PayslipId == null
                && x.SpentOn >= start
                && x.SpentOn <= end)
            .GroupBy(x => x.SpentOn)
            .Select(g => new { Day = g.Key, Total = g.Sum(x => x.AmountEgp), Count = g.Count() })
            .ToListAsync(ct);

        var byCategory = await db.ClinicExpenses
            .Where(x => x.ClinicId == clinicId
                && x.Status == ExpenseStatus.Recorded
                && x.PayslipId == null
                && x.SpentOn >= start
                && x.SpentOn <= end)
            .GroupBy(x => x.CategoryId)
            .Select(g => new { CategoryId = g.Key, Total = g.Sum(x => x.AmountEgp), Count = g.Count() })
            .ToListAsync(ct);

        var categoryNames = await db.ClinicExpenseCategories
            .Where(c => c.ClinicId == clinicId)
            .Select(c => new { c.Id, c.Name })
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var advanceDays = advances.Select(a => (Day: a.Day, a.Total, a.Count)).ToList();
        var payslipDays = payslips.Where(p => p.Day is not null).Select(p => (Day: p.Day!.Value, p.Total, p.Count)).ToList();
        var expenseDays = expenses.Select(x => (Day: x.Day, x.Total, x.Count)).ToList();

        var months = new List<MoneyOutMonthDto>();
        var cursor = new DateOnly(start.Year, start.Month, 1);
        while (cursor <= end)
        {
            var monthEnd = cursor.AddMonths(1).AddDays(-1);
            var inMonth = (DateOnly day) => day >= cursor && day <= monthEnd;
            var monthAdvances = advanceDays.Where(a => inMonth(a.Day)).ToList();
            var monthPayslips = payslipDays.Where(p => inMonth(p.Day)).ToList();
            var monthExpenses = expenseDays.Where(x => inMonth(x.Day)).ToList();
            months.Add(new MoneyOutMonthDto(
                cursor.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
                monthAdvances.Sum(a => a.Total),
                monthAdvances.Sum(a => a.Count),
                monthPayslips.Sum(p => p.Total),
                monthPayslips.Sum(p => p.Count),
                monthExpenses.Sum(x => x.Total),
                monthExpenses.Sum(x => x.Count),
                monthAdvances.Sum(a => a.Total) + monthPayslips.Sum(p => p.Total) + monthExpenses.Sum(x => x.Total)));
            cursor = cursor.AddMonths(1);
        }

        var expensesTotal = expenseDays.Sum(x => x.Total);
        return new MoneyOutDto(
            start,
            end,
            advanceDays.Sum(a => a.Total),
            advanceDays.Sum(a => a.Count),
            payslipDays.Sum(p => p.Total),
            payslipDays.Sum(p => p.Count),
            expensesTotal,
            expenseDays.Sum(x => x.Count),
            advanceDays.Sum(a => a.Total) + payslipDays.Sum(p => p.Total) + expensesTotal,
            byCategory
                .Select(c => new MoneyOutCategoryDto(
                    c.CategoryId,
                    categoryNames.GetValueOrDefault(c.CategoryId, ""),
                    c.Total,
                    c.Count))
                .OrderByDescending(c => c.TotalEgp)
                .ThenBy(c => c.Name, StringComparer.CurrentCulture)
                .ToList(),
            months);
    }

    /// <summary>
    /// The salaries category, created with the rest of the five the first time a clinic needs it. Payroll calls this when
    /// a payslip is marked paid, so the automatic row has a category to sit in.
    /// </summary>
    public async Task<ClinicExpenseCategory> RequireSalariesCategoryAsync(Guid clinicId, CancellationToken ct)
    {
        var categories = await EnsureCategoriesAsync(clinicId, ct);
        return categories.First(c => c.IsSystem);
    }

    /// <summary>
    /// The five categories every clinic starts with, written the first time any of them is needed. The expenses screen, the
    /// payroll row, a materials purchase and a lab cost all call this first, so a clinic never ends up with one category
    /// where it should have five.
    /// </summary>
    public async Task<List<ClinicExpenseCategory>> EnsureCategoriesAsync(Guid clinicId, CancellationToken ct)
    {
        var existing = await db.ClinicExpenseCategories.Where(c => c.ClinicId == clinicId).ToListAsync(ct);
        if (existing.Count > 0)
        {
            return existing;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var seeded = DefaultCategories
            .Select(c => new ClinicExpenseCategory
            {
                ClinicId = clinicId,
                Name = c.Name,
                IsSystem = c.IsSystem,
                CreatedByUserId = null,
                CreatedAt = now,
            })
            .ToList();
        db.ClinicExpenseCategories.AddRange(seeded);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another request seeded this clinic first: its rows are the ones that stand.
            foreach (var row in seeded)
            {
                db.Entry(row).State = EntityState.Detached;
            }

            return await db.ClinicExpenseCategories.Where(c => c.ClinicId == clinicId).ToListAsync(ct);
        }

        return seeded;
    }

    private async Task<ClinicExpense> RequireExpenseAsync(Guid id, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        return await db.ClinicExpenses.FirstOrDefaultAsync(x => x.Id == id && x.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();
    }

    /// <summary>
    /// Attach the receipt of an expense (pdf, jpg or png, at most 10 MB), replacing the previous one. The file goes into
    /// the private bucket the patient files use and is only ever read back through the API, so it is never public.
    /// </summary>
    public async Task<ExpenseReceiptDto> UploadReceiptAsync(Guid id, IFormFile? file, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ExpensesEdit, ct);
        var expense = await RequireExpenseAsync(id, ct);
        if (expense.Status != ExpenseStatus.Recorded)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "This expense is voided: its receipt is not changed.",
                "هذا المصروف ملغى، فلا يمكن تغيير إيصاله.");
        }

        if (expense.PayslipId is not null)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "This expense belongs to a payslip: its receipt is not attached here.",
                "هذا المصروف تابع لكشف مرتب، فلا يمكن إرفاق إيصاله هنا.");
        }

        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "A pdf, jpg or png file is required.");
        }

        if (file.Length > MaxReceiptBytes)
        {
            throw ApiException.Validation("file", "The file must be 10 MB or smaller.");
        }

        await using var stream = file.OpenReadStream();
        var header = new byte[8];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        var extension = DetectReceipt(header.AsSpan(0, read))
            ?? throw ApiException.Validation("file", "Only pdf, jpg and png files are accepted.");
        stream.Position = 0;

        var previous = expense.ReceiptFile is null
            ? null
            : new { Key = expense.ReceiptFile, FileName = expense.ReceiptFileName, Bytes = expense.ReceiptBytes };
        var key = await storage.SaveAsync($"expense-{expense.Id:N}-{Guid.NewGuid():N}.{extension}", stream, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        expense.ReceiptFile = key;
        expense.ReceiptContentType = ReceiptContentTypeOf(extension);
        expense.ReceiptFileName = ReceiptFileName(file.FileName);
        expense.ReceiptBytes = file.Length;
        expense.ReceiptUploadedAt = now;
        expense.UpdatedAt = now;

        // A receipt is a money document: attaching one, or swapping it for another, is written down. The old file stays in
        // the private bucket, and its key lives in this row: nothing is deleted, so the swapped-out receipt is still there.
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            expense.ClinicId,
            current.Id,
            ClinicAudit.ExpenseEntity,
            expense.Id,
            previous is null ? "receiptAttached" : "receiptReplaced",
            now,
            previous,
            new { Key = key, FileName = expense.ReceiptFileName, expense.ReceiptBytes }));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            // Only the file this call wrote is removed: the one the row still points at is untouched.
            await TryDeleteReceiptAsync(key);
            throw;
        }

        return ReceiptOf(expense);
    }

    /// <summary>The receipt of an expense. An expense of another clinic, or one with no receipt, is not found.</summary>
    public async Task<AttachmentFileResult> OpenReceiptAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ExpensesView, ct);
        var expense = await RequireExpenseAsync(id, ct);
        var stream = expense.ReceiptFile is null ? null : await storage.OpenAsync(expense.ReceiptFile, ct);
        return stream is null
            ? throw ApiException.NotFound()
            : new AttachmentFileResult(stream, expense.ReceiptContentType ?? "application/octet-stream", expense.ReceiptFileName ?? "receipt");
    }

    private ExpenseReceiptDto ReceiptOf(ClinicExpense expense) => new(
        storageOptions.Value.PublicBaseUrl.TrimEnd('/') + $"/api/v1/dashboard/expenses/{expense.Id}/receipt",
        expense.ReceiptFileName ?? "receipt",
        expense.ReceiptBytes ?? 0);

    private static string? DetectReceipt(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 4 && header[0] == 0x25 && header[1] == 0x50 && header[2] == 0x44 && header[3] == 0x46)
        {
            return "pdf";
        }

        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
        {
            return "jpg";
        }

        return header.Length >= 8 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
            ? "png"
            : null;
    }

    private static string ReceiptContentTypeOf(string extension) => extension switch
    {
        "pdf" => "application/pdf",
        "jpg" => "image/jpeg",
        _ => "image/png",
    };

    // What the admin called the file, kept for the download name and nothing else.
    private static string ReceiptFileName(string? name)
    {
        var trimmed = Path.GetFileName(name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "receipt";
        }

        return trimmed.Length <= 120 ? trimmed : trimmed[^120..];
    }

    private async Task TryDeleteReceiptAsync(string key)
    {
        try
        {
            await storage.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception)
        {
            // An orphaned file in the bucket is better than a failed upload or a row that points at nothing.
        }
    }

    private async Task<IReadOnlyList<ExpenseDto>> ToDtosAsync(IReadOnlyList<ClinicExpense> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var categoryIds = rows.Select(r => r.CategoryId).Distinct().ToList();
        var names = await db.ClinicExpenseCategories
            .Where(c => categoryIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name })
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        return rows.Select(r => ToDto(r, names.GetValueOrDefault(r.CategoryId, ""))).ToList();
    }

    private async Task<DateOnly> ClinicTodayAsync(CancellationToken ct)
    {
        var clinic = await scope.RequireClinicAsync(ct);
        var zone = ClinicTime.FindZone(clinic.Timezone);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, zone));
    }

    private static ExpenseStatus ParseStatus(string status) => status.Trim().ToLowerInvariant() switch
    {
        "recorded" => ExpenseStatus.Recorded,
        "voided" => ExpenseStatus.Voided,
        _ => throw ApiException.Validation("status", "status must be Recorded or Voided."),
    };

    // Only what the endpoints return: the audit is not a place to learn something the screen hides.
    private static object Snapshot(ClinicExpense expense, string categoryName) => new
    {
        CategoryName = categoryName,
        expense.AmountEgp,
        expense.SpentOn,
        expense.Note,
        expense.PayslipId,
        Status = expense.Status.ToString(),
        expense.VoidedReason,
    };

    private static ExpenseDto ToDto(ClinicExpense expense, string categoryName) => new(
        expense.Id,
        expense.CategoryId,
        categoryName,
        expense.AmountEgp,
        expense.SpentOn,
        expense.Note,
        expense.PayslipId is not null,
        expense.PayslipId,
        expense.Status.ToString(),
        expense.VoidedAt,
        expense.VoidedReason,
        expense.CreatedByUserId,
        expense.CreatedAt,
        expense.ReceiptFile is not null,
        expense.ReceiptFileName,
        expense.ReceiptBytes,
        expense.ReceiptUploadedAt);
}
