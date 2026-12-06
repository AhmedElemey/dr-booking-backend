namespace Moonlight.Api.Domain;

/// <summary>Where an advance stands. An advance is money already handed over; nothing here is an expense.</summary>
public enum AdvanceStatus
{
    /// <summary>Money out, not paid back yet, or only partly paid back.</summary>
    Open,

    /// <summary>Paid back in full by instalments taken off payslips.</summary>
    Closed,

    /// <summary>Handed back or written off. It stops counting as money out, and the reason is in the clinic audit.</summary>
    Cancelled,
}

/// <summary>
/// Money handed to a staff member before it was earned, paid back out of later payslips. Giving one is a cash movement,
/// not an expense: the month's salaries expense is the payslip before advances are taken off it (owner's decision 5).
/// </summary>
public class StaffAdvance
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid StaffMemberId { get; set; }

    /// <summary>What was handed over, in EGP, two decimals.</summary>
    public decimal AmountEgp { get; set; }

    /// <summary>The clinic-local day the money was handed over: the day it counts as money out of the cash box.</summary>
    public DateOnly GivenOn { get; set; }

    public string? Reason { get; set; }

    public AdvanceStatus Status { get; set; } = AdvanceStatus.Open;

    public DateTime? CancelledAt { get; set; }

    public string? CancelledReason { get; set; }

    public Guid? CancelledByUserId { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// One instalment of an advance taken off a payslip. Written by payroll, never by hand, and never a new money-out line:
/// the cash already left when the advance was given. A row without a payslip is an instalment recorded against the
/// advance before payslips existed, and payroll fills <see cref="PayslipId"/> from the day it does.
/// </summary>
public class StaffAdvanceRepayment
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid StaffMemberId { get; set; }

    public Guid StaffAdvanceId { get; set; }

    public decimal AmountEgp { get; set; }

    /// <summary>The payslip this instalment was taken on, once payslips exist.</summary>
    public Guid? PayslipId { get; set; }

    /// <summary>The clinic-local day the instalment was taken.</summary>
    public DateOnly TakenOn { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// When the payslip this instalment was taken on is reopened, the instalment stops counting: the money was never
    /// really taken, so the advance owes it again. The row stays, with the day and the reason, so the trail is kept.
    /// </summary>
    public DateTime? CancelledAt { get; set; }

    public string? CancelledReason { get; set; }

    public Guid? CancelledByUserId { get; set; }
}

/// <summary>Where a payslip stands. A draft is being prepared; finalized is the month's record; paid adds the day and the way.</summary>
public enum PayslipStatus
{
    Draft,

    /// <summary>The month is closed: the numbers are fixed, the advance instalment is taken, and the row is audited.</summary>
    Finalized,

    /// <summary>The money left the clinic. The day and the way are recorded; nothing here pays anyone.</summary>
    Paid,
}

/// <summary>What a line on a payslip is: money added to the month, or money taken off it.</summary>
public enum PayslipLineKind
{
    Bonus,
    Deduction,
}

/// <summary>How the money left the clinic when a payslip was marked paid. Recorded only.</summary>
public enum PayslipPaymentMethod
{
    Cash,
    Transfer,
}

/// <summary>
/// One month's salary for one person on the team. The clinic records it; nothing here pays anyone. The base is the salary
/// in force at the end of that month, bonuses and deductions are lines with a reason, the advance instalment is taken off
/// when the payslip is finalized, and the net is what is left. The month is a calendar month in clinic time.
/// </summary>
public class Payslip
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid StaffMemberId { get; set; }

    /// <summary>The calendar year of the salary month, in clinic time.</summary>
    public int PeriodYear { get; set; }

    /// <summary>The calendar month, 1 to 12, in clinic time.</summary>
    public int PeriodMonth { get; set; }

    /// <summary>The monthly salary the month is built on, copied when the draft is opened so a later raise does not rewrite it.</summary>
    public decimal BaseSalaryEgp { get; set; }

    /// <summary>The sum of the bonus lines, fixed at finalize.</summary>
    public decimal BonusEgp { get; set; }

    /// <summary>The sum of the deduction lines, fixed at finalize. Never automatic: each line has a reason.</summary>
    public decimal DeductionEgp { get; set; }

    /// <summary>What was taken off this month for advances. Never more than the month can carry: the net stays at or above zero.</summary>
    public decimal AdvanceInstalmentEgp { get; set; }

    /// <summary>Base plus bonuses minus deductions minus the advance instalment. Zero at the lowest.</summary>
    public decimal NetEgp { get; set; }

    public PayslipStatus Status { get; set; } = PayslipStatus.Draft;

    public string? Notes { get; set; }

    public DateTime? FinalizedAt { get; set; }

    public Guid? FinalizedByUserId { get; set; }

    /// <summary>The clinic-local day the money left, once the payslip is marked paid.</summary>
    public DateOnly? PaidOn { get; set; }

    public PayslipPaymentMethod? PaymentMethod { get; set; }

    public DateTime? PaidAt { get; set; }

    public Guid? PaidByUserId { get; set; }

    /// <summary>When the payslip was last reopened, with the reason the admin gave. The row goes back to a draft.</summary>
    public DateTime? ReopenedAt { get; set; }

    public string? ReopenedReason { get; set; }

    public Guid? ReopenedByUserId { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// A bonus or a deduction on one payslip, with the reason the admin wrote. Lateness and absence are a report, never an
/// automatic deduction: the admin adds a line and says why.
/// </summary>
public class PayslipLine
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid PayslipId { get; set; }

    public PayslipLineKind Kind { get; set; }

    /// <summary>Always positive; the kind decides whether it adds to the month or is taken off it.</summary>
    public decimal AmountEgp { get; set; }

    public required string Reason { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// A line is cancelled, never deleted: the month's sums ignore it, and the row keeps what it was and why it went.
    /// </summary>
    public DateTime? CancelledAt { get; set; }

    public string? CancelledReason { get; set; }

    public Guid? CancelledByUserId { get; set; }
}
