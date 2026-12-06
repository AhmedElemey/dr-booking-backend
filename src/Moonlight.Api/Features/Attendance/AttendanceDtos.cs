namespace Moonlight.Api.Features.Attendance;

/// <summary>When one person is expected at the clinic. Times are clinic wall-clock, <c>HH:mm</c>.</summary>
public sealed record WorkScheduleDto(Guid Id, DateOnly EffectiveFrom, string StartsAt, string EndsAt, int GraceMinutes, int WorkDaysMask);

/// <summary>A schedule change, starting from its own date. Every field is optional: what is left out keeps its value.</summary>
public sealed record SetWorkScheduleDto(string? StartsAt, string? EndsAt, int? GraceMinutes, int? WorkDaysMask, DateOnly? EffectiveFrom);

/// <summary>One check-in and its check-out. <c>MinutesWorked</c> is null while the entry is still open.</summary>
public sealed record AttendanceEntryDto(Guid Id, DateOnly WorkDate, DateTime CheckedInAt, DateTime? CheckedOutAt, int? MinutesWorked, string? Note);

/// <summary>One clinic-local day for one person: whether it was a working day, and what happened on it.</summary>
public sealed record AttendanceDayDto(DateOnly WorkDate, bool Scheduled, bool Absent, int LateMinutes, int MinutesWorked, List<AttendanceEntryDto> Entries);

/// <summary>A person's days in the range, with the totals the report shows.</summary>
public sealed record StaffAttendanceDto(Guid StaffMemberId, string FullName, int LateMinutes, int MinutesWorked, int AbsentDays, List<AttendanceDayDto> Days);

/// <summary>
/// An admin clocking someone in or out on their behalf. <c>At</c> and <c>Reason</c> are the correction: with an instant
/// that carries its own offset the admin is fixing a day that was not recorded when it happened, the reason is required,
/// and the change is audited.
/// </summary>
public sealed record StaffCheckDto(
    Guid StaffMemberId,
    string? Note,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(OffsetInstantConverter))] DateTimeOffset? At,
    string? Reason);
