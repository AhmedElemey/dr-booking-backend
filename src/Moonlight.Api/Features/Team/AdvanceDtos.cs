namespace Moonlight.Api.Features.Team;

// Advances: money handed to a member of the team before it was earned. Clinic admins only, like the staff records they
// belong to, so a reception user, a doctor and the person themselves never see this.

public sealed record AdvanceDto(
    Guid Id,
    Guid StaffMemberId,
    string StaffName,
    decimal AmountEgp,
    DateOnly GivenOn,
    string? Reason,
    string Status,
    decimal RepaidEgp,
    decimal OutstandingEgp,
    DateTime? CancelledAt,
    string? CancelledReason,
    Guid CreatedByUserId,
    DateTime CreatedAt);

public sealed record CreateAdvanceDto(Guid? StaffMemberId, decimal? AmountEgp, DateOnly? GivenOn, string? Reason);

public sealed record CancelAdvanceDto(string? Reason);

/// <summary>What one person still owes the clinic, for the payroll screen and for ending someone's work.</summary>
public sealed record AdvanceBalanceDto(
    Guid StaffMemberId,
    string StaffName,
    string StaffStatus,
    decimal OutstandingEgp);
