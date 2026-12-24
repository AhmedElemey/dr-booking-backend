using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Attendance;

/// <summary>
/// Attendance for the clinic's team: one fixed schedule per person, and check-in entries that an employee writes for
/// themselves or a clinic admin writes for them. Several entries a day are allowed and the day's hours are their sum.
/// Nothing here looks at where the person was, and nothing here is money: lateness and absence are read off these
/// entries against the schedule, and any deduction from them is a manual decision recorded on the payslip.
/// </summary>
public sealed class AttendanceService(
    MoonlightDbContext db,
    DashboardScope scope,
    CurrentUser current,
    PermissionService permissions,
    TimeProvider clock)
{
    /// <summary>How far back a report may look in one request.</summary>
    public const int MaximumDays = 92;

    // ---- the employee's own side ----

    /// <summary>This person's own attendance in the range. Their record is found through the account they sign in with.</summary>
    public async Task<StaffAttendanceDto> MineAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var staff = await OwnStaffAsync(ct);
        var (start, end) = await RangeAsync(from, to, ct);
        return (await ReportAsync(start, end, staff.Id, ct)).Single();
    }

    /// <summary>Clock myself in. A second check-in while an entry is still open is refused.</summary>
    public async Task<AttendanceEntryDto> CheckInMineAsync(string? note, CancellationToken ct)
    {
        var staff = await OwnStaffAsync(ct);
        return await CheckInAsync(staff, note, null, null, ct);
    }

    /// <summary>Clock myself out: closes the entry that is open.</summary>
    public async Task<AttendanceEntryDto> CheckOutMineAsync(CancellationToken ct)
    {
        var staff = await OwnStaffAsync(ct);
        return await CheckOutAsync(staff, null, null, ct);
    }

    // ---- the clinic admin's side ----

    /// <summary>The report for one person, or for everyone still working at the clinic.</summary>
    public async Task<List<StaffAttendanceDto>> ReportForClinicAsync(DateOnly? from, DateOnly? to, Guid? staffMemberId, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var (start, end) = await RangeAsync(from, to, ct);
        return await ReportAsync(start, end, staffMemberId, ct);
    }

    public async Task<AttendanceEntryDto> CheckInForAsync(Guid staffMemberId, string? note, DateTimeOffset? at, string? reason, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        return await CheckInAsync(await RequireStaffAsync(staffMemberId, ct), note, at, reason, ct);
    }

    public async Task<AttendanceEntryDto> CheckOutForAsync(Guid staffMemberId, DateTimeOffset? at, string? reason, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        return await CheckOutAsync(await RequireStaffAsync(staffMemberId, ct), at, reason, ct);
    }

    /// <summary>The schedule in force today, or the newest one on record when none is in force yet.</summary>
    public async Task<WorkScheduleDto> GetScheduleAsync(Guid staffMemberId, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var staff = await RequireStaffAsync(staffMemberId, ct);
        var today = await ClinicTodayAsync(ct);
        var schedule = await ScheduleInForceAsync(staff.Id, today, ct)
            ?? await db.WorkSchedules.Where(s => s.StaffMemberId == staff.Id).OrderByDescending(s => s.EffectiveFrom).FirstOrDefaultAsync(ct)
            ?? throw ApiException.NotFound();
        return ToDto(schedule);
    }

    /// <summary>Set the schedule from a date. A row already on that date is rewritten, so one date holds one schedule.</summary>
    public async Task<WorkScheduleDto> SetScheduleAsync(Guid staffMemberId, SetWorkScheduleDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var staff = await RequireStaffAsync(staffMemberId, ct);
        var today = await ClinicTodayAsync(ct);
        var errors = new ValidationErrors();

        var effectiveFrom = request.EffectiveFrom ?? today;
        errors.Require(effectiveFrom >= staff.HiredOn, "effectiveFrom", "effectiveFrom cannot be before the hiring date.");

        var previous = await ScheduleInForceAsync(staff.Id, effectiveFrom, ct);
        var startsAt = previous?.StartsAt ?? new TimeOnly(9, 0);
        var endsAt = previous?.EndsAt ?? new TimeOnly(17, 0);
        var grace = previous?.GraceMinutes ?? 10;
        var mask = previous?.WorkDaysMask ?? WorkSchedule.SundayToThursday;

        if (request.StartsAt is not null)
        {
            errors.Require(TimeOnly.TryParseExact(request.StartsAt, "HH:mm", out var parsed), "startsAt", "startsAt must be HH:mm.");
            if (TimeOnly.TryParseExact(request.StartsAt, "HH:mm", out var value))
            {
                startsAt = value;
            }
        }

        if (request.EndsAt is not null)
        {
            errors.Require(TimeOnly.TryParseExact(request.EndsAt, "HH:mm", out var parsed), "endsAt", "endsAt must be HH:mm.");
            if (TimeOnly.TryParseExact(request.EndsAt, "HH:mm", out var value))
            {
                endsAt = value;
            }
        }

        if (request.GraceMinutes is { } requestedGrace)
        {
            errors.Require(requestedGrace is >= 0 and <= 120, "graceMinutes", "graceMinutes must be between 0 and 120.");
            grace = requestedGrace;
        }

        if (request.WorkDaysMask is { } requestedMask)
        {
            errors.Require(requestedMask is > 0 and <= 0b1111111, "workDaysMask", "workDaysMask must name at least one day.");
            mask = requestedMask;
        }

        errors.Require(startsAt != endsAt, "endsAt", "The working day cannot end when it starts.");
        errors.ThrowIfAny();

        var row = await db.WorkSchedules.FirstOrDefaultAsync(s => s.StaffMemberId == staff.Id && s.EffectiveFrom == effectiveFrom, ct);
        if (row is null)
        {
            row = new WorkSchedule
            {
                ClinicId = staff.ClinicId,
                StaffMemberId = staff.Id,
                EffectiveFrom = effectiveFrom,
                CreatedAt = clock.GetUtcNow().UtcDateTime,
            };
            db.WorkSchedules.Add(row);
        }

        row.StartsAt = startsAt;
        row.EndsAt = endsAt;
        row.GraceMinutes = grace;
        row.WorkDaysMask = mask;
        row.ChangedByUserId = current.Id;

        db.ClinicAuditLog.Add(ClinicAudit.Record(
            staff.ClinicId,
            current.Id,
            ClinicAudit.StaffEntity,
            staff.Id,
            "schedule_changed",
            clock.GetUtcNow().UtcDateTime,
            null,
            $"starts {startsAt:HH:mm}, ends {endsAt:HH:mm}, grace {grace} min, days {mask}, from {effectiveFrom:yyyy-MM-dd}"));

        await db.SaveChangesAsync(ct);
        return ToDto(row);
    }

    // ---- shared ----

    /// <summary>The entity name these rows use for themselves in the clinic audit.</summary>
    private const string AuditEntity = "attendanceEntry";

    private static void RequireActive(StaffMember staff)
    {
        if (staff.Status != StaffStatus.Active)
        {
            throw new ApiException(ErrorCodes.InvalidTransition, "This person is no longer on the team.", "هذا الشخص لم يعد ضمن الفريق.");
        }
    }

    /// <summary>A correction sets its own instant and has to say why; a plain check-in or check-out is now.</summary>
    private static DateTime CorrectedTime(DateTimeOffset? at, string? reason, DateTime now)
    {
        if (at is null)
        {
            return now;
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ApiException(ErrorCodes.ValidationFailed, "A correction needs a reason.", "يجب كتابة سبب التصحيح.");
        }

        // The offset is part of the correction: an instant without one is a guess at which wall clock was meant.
        var when = at.Value.UtcDateTime;
        if (when > now)
        {
            throw new ApiException(ErrorCodes.ValidationFailed, "A correction cannot be in the future.", "لا يمكن أن يكون وقت التصحيح في المستقبل.");
        }

        return when;
    }

    private async Task<AttendanceEntryDto> CheckInAsync(StaffMember staff, string? note, DateTimeOffset? at, string? reason, CancellationToken ct)
    {
        RequireActive(staff);
        var open = await db.AttendanceEntries.FirstOrDefaultAsync(a => a.StaffMemberId == staff.Id && a.CheckedOutAt == null, ct);
        if (open is not null)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "This person is already clocked in. Clock out first.",
                "حضور هذا الشخص مسجل بالفعل. سجّل الانصراف أولًا.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var when = CorrectedTime(at, reason, now);

        // A correction that lands inside an entry this person already has would make the day's hours double-count.
        if (at is not null)
        {
            var inside = await db.AttendanceEntries
                .Where(a => a.StaffMemberId == staff.Id
                    && a.CheckedInAt <= when
                    && (a.CheckedOutAt == null || when <= a.CheckedOutAt.Value))
                .AnyAsync(ct);
            if (inside)
            {
                throw new ApiException(
                    ErrorCodes.InvalidTransition,
                    "The correction falls inside an entry that is already recorded.",
                    "يقع وقت التصحيح داخل فترة حضور مسجلة بالفعل.");
            }
        }

        var entry = new AttendanceEntry
        {
            ClinicId = staff.ClinicId,
            StaffMemberId = staff.Id,
            WorkDate = await ClinicDateOfAsync(when, ct),
            CheckedInAt = when,
            RecordedByUserId = current.Id,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AttendanceEntries.Add(entry);
        if (at is not null)
        {
            db.ClinicAuditLog.Add(ClinicAudit.Record(
                staff.ClinicId,
                current.Id,
                AuditEntity,
                entry.Id,
                "checked_in_by_hand",
                now,
                null,
                $"in at {when:yyyy-MM-dd HH:mm} UTC on {entry.WorkDate:yyyy-MM-dd}",
                reason!.Trim()));
        }

        await db.SaveChangesAsync(ct);
        return ToDto(entry);
    }

    private async Task<AttendanceEntryDto> CheckOutAsync(StaffMember staff, DateTimeOffset? at, string? reason, CancellationToken ct)
    {
        // No Active check here: somebody who has left keeps their last entry open otherwise, and closing it is the fix.
        var open = await db.AttendanceEntries
            .Where(a => a.StaffMemberId == staff.Id && a.CheckedOutAt == null)
            .OrderByDescending(a => a.CheckedInAt)
            .FirstOrDefaultAsync(ct)
            ?? throw new ApiException(ErrorCodes.InvalidTransition, "This person is not clocked in.", "لا يوجد تسجيل حضور مفتوح لهذا الشخص.");

        var now = clock.GetUtcNow().UtcDateTime;
        var when = CorrectedTime(at, reason, now);
        var closes = when < open.CheckedInAt ? open.CheckedInAt : when;

        // A corrected check-out stretches the entry to the instant it names, so it must not reach into an entry the
        // person already has: those hours would be counted twice.
        if (at is not null)
        {
            var overlaps = await db.AttendanceEntries
                .AnyAsync(a => a.StaffMemberId == staff.Id
                    && a.Id != open.Id
                    && a.CheckedInAt <= closes
                    && (a.CheckedOutAt == null || a.CheckedOutAt >= open.CheckedInAt), ct);
            if (overlaps)
            {
                throw new ApiException(
                    ErrorCodes.InvalidTransition,
                    "The correction would overlap an entry that is already recorded.",
                    "يتداخل هذا التصحيح مع فترة حضور مسجلة بالفعل.");
            }
        }

        open.CheckedOutAt = closes;
        open.UpdatedAt = now;
        if (at is not null)
        {
            db.ClinicAuditLog.Add(ClinicAudit.Record(
                staff.ClinicId,
                current.Id,
                AuditEntity,
                open.Id,
                "checked_out_by_hand",
                now,
                null,
                $"out at {open.CheckedOutAt:yyyy-MM-dd HH:mm} UTC on {open.WorkDate:yyyy-MM-dd}",
                reason!.Trim()));
        }

        await db.SaveChangesAsync(ct);
        return ToDto(open);
    }

    private async Task<List<StaffAttendanceDto>> ReportAsync(DateOnly start, DateOnly end, Guid? staffMemberId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var today = await ClinicTodayAsync(ct);
        var zone = await ZoneAsync(ct);
        var holidays = (await db.ClinicHolidays
                .Where(h => h.ClinicId == clinicId && h.Date >= start && h.Date <= end)
                .Select(h => h.Date)
                .ToListAsync(ct))
            .ToHashSet();
        var staffQuery = db.StaffMembers.Where(s => s.ClinicId == clinicId);
        if (staffMemberId is { } only)
        {
            staffQuery = staffQuery.Where(s => s.Id == only);
        }

        var staff = await staffQuery.OrderBy(s => s.FullName).ToListAsync(ct);
        if (staffMemberId is not null && staff.Count == 0)
        {
            throw ApiException.NotFound();
        }

        var ids = staff.Select(s => s.Id).ToList();
        var entries = await db.AttendanceEntries
            .Where(a => a.ClinicId == clinicId && ids.Contains(a.StaffMemberId) && a.WorkDate >= start && a.WorkDate <= end)
            .OrderBy(a => a.CheckedInAt)
            .ToListAsync(ct);
        var schedules = await db.WorkSchedules
            .Where(s => s.ClinicId == clinicId && ids.Contains(s.StaffMemberId) && s.EffectiveFrom <= end)
            .OrderBy(s => s.EffectiveFrom)
            .ToListAsync(ct);

        var result = new List<StaffAttendanceDto>(staff.Count);
        foreach (var person in staff)
        {
            var days = new List<AttendanceDayDto>();
            var lateTotal = 0;
            var minutesTotal = 0;
            var absent = 0;

            for (var day = start; day <= end; day = day.AddDays(1))
            {
                var schedule = schedules
                    .Where(s => s.StaffMemberId == person.Id && s.EffectiveFrom <= day)
                    .OrderByDescending(s => s.EffectiveFrom)
                    .FirstOrDefault();
                var scheduled = schedule is not null
                    && schedule.WorksOn(day.DayOfWeek)
                    && day >= person.HiredOn
                    && (person.EndedOn is null || day <= person.EndedOn.Value)
                    && !holidays.Contains(day);

                var dayEntries = entries.Where(a => a.StaffMemberId == person.Id && a.WorkDate == day).ToList();
                var minutes = dayEntries.Where(a => a.CheckedOutAt is not null).Sum(a => (int)(a.CheckedOutAt!.Value - a.CheckedInAt).TotalMinutes);
                var late = 0;
                if (scheduled && dayEntries.Count > 0 && schedule is not null)
                {
                    var expected = day.ToDateTime(schedule.StartsAt).AddMinutes(schedule.GraceMinutes);
                    var first = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(dayEntries[0].CheckedInAt, DateTimeKind.Utc), zone);
                    late = first > expected ? (int)Math.Round((first - expected).TotalMinutes) : 0;
                }

                var isAbsent = scheduled && dayEntries.Count == 0 && day < today;
                if (isAbsent)
                {
                    absent++;
                }

                lateTotal += late;
                minutesTotal += minutes;
                if (scheduled || dayEntries.Count > 0)
                {
                    days.Add(new AttendanceDayDto(day, scheduled, isAbsent, late, minutes, dayEntries.Select(ToDto).ToList()));
                }
            }

            result.Add(new StaffAttendanceDto(person.Id, person.FullName, lateTotal, minutesTotal, absent, days));
        }

        return result;
    }

    private async Task<StaffMember> OwnStaffAsync(CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var membershipId = await db.Memberships
            .Where(m => m.UserId == current.Id && m.ClinicId == clinicId)
            .Select(m => (Guid?)m.Id)
            .FirstOrDefaultAsync(ct)
            ?? throw new ApiException(ErrorCodes.Forbidden);

        return await db.StaffMembers.FirstOrDefaultAsync(s => s.ClinicId == clinicId && s.MembershipId == membershipId, ct)
            ?? throw ApiException.NotFound();
    }

    private async Task<StaffMember> RequireStaffAsync(Guid id, CancellationToken ct) =>
        await db.StaffMembers.FirstOrDefaultAsync(s => s.Id == id && s.ClinicId == scope.ClinicId, ct) ?? throw ApiException.NotFound();

    private Task<WorkSchedule?> ScheduleInForceAsync(Guid staffMemberId, DateOnly day, CancellationToken ct) =>
        db.WorkSchedules
            .Where(s => s.StaffMemberId == staffMemberId && s.EffectiveFrom <= day)
            .OrderByDescending(s => s.EffectiveFrom)
            .FirstOrDefaultAsync(ct);

    private async Task<(DateOnly Start, DateOnly End)> RangeAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var end = to ?? await ClinicTodayAsync(ct);
        var start = from ?? end.AddDays(-29);
        if (start > end)
        {
            throw new ApiException(ErrorCodes.ValidationFailed, "The range starts after it ends.", "يجب ألا يكون تاريخ البداية بعد تاريخ النهاية.");
        }

        if (end.DayNumber - start.DayNumber + 1 > MaximumDays)
        {
            throw new ApiException(
                ErrorCodes.ValidationFailed,
                $"A report covers at most {MaximumDays} days.",
                $"يغطي التقرير {MaximumDays} يومًا على الأكثر.");
        }

        return (start, end);
    }

    private async Task<DateOnly> ClinicTodayAsync(CancellationToken ct) =>
        await ClinicDateOfAsync(clock.GetUtcNow().UtcDateTime, ct);

    private async Task<DateOnly> ClinicDateOfAsync(DateTime utc, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));
    }

    private async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        var clinic = await scope.RequireClinicAsync(ct);
        return ClinicTime.FindZone(clinic.Timezone);
    }

    private static WorkScheduleDto ToDto(WorkSchedule s) =>
        new(s.Id, s.EffectiveFrom, s.StartsAt.ToString("HH:mm"), s.EndsAt.ToString("HH:mm"), s.GraceMinutes, s.WorkDaysMask);

    private static AttendanceEntryDto ToDto(AttendanceEntry a) =>
        new(
            a.Id,
            a.WorkDate,
            a.CheckedInAt,
            a.CheckedOutAt,
            a.CheckedOutAt is null ? null : (int)(a.CheckedOutAt.Value - a.CheckedInAt).TotalMinutes,
            a.Note);
}
