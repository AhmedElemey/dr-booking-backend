namespace Moonlight.Api.Features.Finance;

// Expenses and the money-out view: what the clinic spent, and what left it in a month. Clinic admins only, so reception,
// a doctor and the person the money was spent on never see this.

/// <summary>One kind of spending the clinic keeps, as the expenses screen lists it.</summary>
public sealed record ExpenseCategoryDto(Guid Id, string Name, bool IsSystem);

/// <summary>A new category the clinic adds. The name is what the admin typed, trimmed.</summary>
public sealed record CreateExpenseCategoryDto(string? Name);

/// <summary>
/// One expense. <c>IsAutomatic</c> is the salaries row payroll writes when a payslip is marked paid, and
/// <c>PayslipId</c> says which month it records; the money-out view leaves that row out of its expenses total.
/// </summary>
public sealed record ExpenseDto(
    Guid Id,
    Guid CategoryId,
    string CategoryName,
    decimal AmountEgp,
    DateOnly SpentOn,
    string? Note,
    bool IsAutomatic,
    Guid? PayslipId,
    string Status,
    DateTime? VoidedAt,
    string? VoidedReason,
    Guid CreatedByUserId,
    DateTime CreatedAt,
    bool HasReceipt,
    string? ReceiptFileName,
    long? ReceiptBytes,
    DateTime? ReceiptUploadedAt);

/// <summary>The receipt of an expense as the upload answers it: where to read it back, what it was called, its size.</summary>
public sealed record ExpenseReceiptDto(string Url, string FileName, long Bytes);

/// <summary>A new expense. The category must be one of this clinic's, and not the salaries one.</summary>
public sealed record CreateExpenseDto(Guid? CategoryId, decimal? AmountEgp, DateOnly? SpentOn, string? Note);

/// <summary>Undoing an expense: the reason is required and goes into the clinic audit.</summary>
public sealed record VoidExpenseDto(string? Reason);

/// <summary>One month of money out, split by what it was.</summary>
public sealed record MoneyOutMonthDto(
    string Month,
    decimal AdvancesEgp,
    int AdvanceCount,
    decimal PayslipsEgp,
    int PayslipCount,
    decimal ExpensesEgp,
    int ExpenseCount,
    decimal TotalEgp);

/// <summary>What the clinic spent in one category over the range.</summary>
public sealed record MoneyOutCategoryDto(Guid CategoryId, string Name, decimal TotalEgp, int Count);

/// <summary>
/// Money out of the clinic over a range: advances on the day they were handed over, the net of payslips on the day they
/// were marked paid, and expenses on the day they were spent, without the automatic salaries rows. Totals per type, and
/// a line for each month so the range reads as a month-by-month view.
/// </summary>
public sealed record MoneyOutDto(
    DateOnly From,
    DateOnly To,
    decimal AdvancesEgp,
    int AdvanceCount,
    decimal PayslipsEgp,
    int PayslipCount,
    decimal ExpensesEgp,
    int ExpenseCount,
    decimal TotalEgp,
    List<MoneyOutCategoryDto> ExpensesByCategory,
    List<MoneyOutMonthDto> Months);
