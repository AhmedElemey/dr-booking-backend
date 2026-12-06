namespace Moonlight.Api.Features.Team;

// Payslips: one month's salary for one person on the team, recorded and never paid from here. Clinic admins only, like the
// staff records and the advances they belong to, so reception, a doctor and the person themselves never see this.

/// <summary>One bonus or deduction on a payslip, with the reason the admin wrote.</summary>
public sealed record PayslipLineDto(
    Guid Id,
    string Kind,
    decimal AmountEgp,
    string Reason,
    Guid CreatedByUserId,
    DateTime CreatedAt,
    DateTime? CancelledAt,
    string? CancelledReason);

/// <summary>One instalment this payslip took off an advance.</summary>
public sealed record PayslipInstalmentDto(Guid AdvanceId, decimal AmountEgp, DateOnly TakenOn);

/// <summary>
/// A payslip as the payroll screen reads it. <c>NetEgp</c> is base plus bonuses minus deductions minus the advance
/// instalment, and is zero until the payslip is finalized.
/// </summary>
public sealed record PayslipDto(
    Guid Id,
    Guid StaffMemberId,
    string StaffName,
    string JobTitle,
    int PeriodYear,
    int PeriodMonth,
    decimal BaseSalaryEgp,
    decimal BonusEgp,
    decimal DeductionEgp,
    decimal AdvanceInstalmentEgp,
    decimal NetEgp,
    string Status,
    string? Notes,
    DateTime? FinalizedAt,
    DateOnly? PaidOn,
    string? PaymentMethod,
    DateTime? PaidAt,
    DateTime? ReopenedAt,
    string? ReopenedReason,
    List<PayslipLineDto> Lines,
    List<PayslipInstalmentDto> Instalments,
    Guid CreatedByUserId,
    DateTime CreatedAt);

public sealed record CreatePayslipDto(Guid? StaffMemberId, int? Year, int? Month, string? Notes);

public sealed record UpdatePayslipDto(string? Notes);

public sealed record AddPayslipLineDto(string? Kind, decimal? AmountEgp, string? Reason);

public sealed record MarkPayslipPaidDto(DateOnly? PaidOn, string? Method);

/// <summary>
/// How much of the advance this month takes. Left out, the month takes as much as it can carry; given, it is the admin's
/// own figure, never more than is still owed and never more than the month can carry.
/// </summary>
public sealed record FinalizePayslipDto(decimal? AdvanceInstalmentEgp);

public sealed record CancelPayslipLineDto(string? Reason);

public sealed record ReopenPayslipDto(string? Reason);

/// <summary>
/// What the month's attendance says before a deduction is entered: days expected, days absent, minutes late, and the
/// deduction it would mean if the admin took one day's pay per absent day. A suggestion only, never applied by itself.
/// </summary>
public sealed record PayslipSuggestionDto(
    Guid StaffMemberId,
    string StaffName,
    int PeriodYear,
    int PeriodMonth,
    decimal BaseSalaryEgp,
    int ScheduledDays,
    int AbsentDays,
    int LateMinutes,
    int MinutesWorked,
    decimal SuggestedDeductionEgp,
    decimal OutstandingAdvanceEgp,
    string NoteCode,
    string Note);

/// <summary>
/// The codes the dashboard words itself, so the hint reads in the admin's language instead of in the API's English.
/// A client that does not know a code falls back to <see cref="PayslipSuggestionDto.Note"/>.
/// </summary>
public static class PayslipNoteCodes
{
    /// <summary>No work schedule covers the month, so the attendance figures are empty.</summary>
    public const string NoSchedule = "noSchedule";

    /// <summary>The figures come from the days the person was scheduled to work.</summary>
    public const string Attendance = "attendance";
}
