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
}
