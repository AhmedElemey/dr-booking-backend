namespace Moonlight.Api.Features.Team;

// What the dashboard's team screen sends and receives. Salary and phone appear only here, and these routes are clinic-admin
// only, so they never reach a reception user, a doctor or the person themselves.

public sealed record StaffDto(
    Guid Id,
    string FullName,
    string JobTitle,
    string? Phone,
    decimal MonthlySalaryEgp,
    DateOnly HiredOn,
    DateOnly? EndedOn,
    string Status,
    Guid? MembershipId,
    string? Notes,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record CreateStaffDto(
    string? FullName,
    string? JobTitle,
    string? Phone,
    decimal? MonthlySalaryEgp,
    DateOnly? HiredOn,
    string? Notes);

/// <summary>Every field is optional: what is sent replaces, what is absent keeps its value.</summary>
public sealed record UpdateStaffDto(
    string? FullName,
    string? JobTitle,
    string? Phone,
    decimal? MonthlySalaryEgp,
    DateOnly? HiredOn,
    string? Notes);

public sealed record EndStaffDto(DateOnly? EndedOn, string? Reason);

public sealed record LinkStaffDto(Guid? MembershipId);

/// <summary>A membership of this clinic that no staff record points at yet: who could be linked.</summary>
public sealed record LinkableMembershipDto(Guid MembershipId, Guid UserId, string FullName, string Phone, string Role);

public sealed record SalaryHistoryDto(
    Guid Id,
    DateOnly EffectiveFrom,
    decimal MonthlySalaryEgp,
    Guid ChangedByUserId,
    DateTime CreatedAt);

public sealed record AuditEntryDto(
    Guid Id,
    Guid ActorUserId,
    string Action,
    string? Reason,
    string? BeforeJson,
    string? AfterJson,
    DateTime CreatedAt);
