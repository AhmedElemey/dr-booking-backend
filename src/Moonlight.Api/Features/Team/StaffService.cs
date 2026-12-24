using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Calendar;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Team;

/// <summary>
/// The clinic's staff records. Every route here is clinic-admin only, so salary and phone never reach a reception user, a
/// doctor or the person themselves. The salary is stored, never computed: no advances, no deductions, no payslips.
/// </summary>
public sealed class StaffService(MoonlightDbContext db, DashboardScope scope, CurrentUser current, PermissionService permissions, TimeProvider clock,
    CalendarSecretProtector calendarProtector, IGoogleCalendarClient google, ILogger<StaffService> logger)
{
    public async Task<PagedResult<StaffDto>> ListAsync(string? status, string? q, PageRequest page, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var clinicId = scope.ClinicId;

        var query = db.StaffMembers.Where(s => s.ClinicId == clinicId);
        if (!string.IsNullOrWhiteSpace(status))
        {
            var parsed = ParseStatus(status);
            query = query.Where(s => s.Status == parsed);
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = $"%{q.Trim()}%";
            query = query.Where(s =>
                EF.Functions.ILike(s.FullName, pattern)
                || EF.Functions.ILike(s.JobTitle, pattern)
                || (s.Phone != null && EF.Functions.ILike(s.Phone, pattern)));
        }

        var ordered = query.OrderBy(s => s.FullName).ThenBy(s => s.Id);
        return await ordered.ToPagedAsync(
            page,
            rows => Task.FromResult<IReadOnlyList<StaffDto>>(rows.Select(ToDto).ToList()),
            ct);
    }

    public async Task<StaffDto> GetAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        return ToDto(await RequireStaffAsync(id, ct));
    }

    public async Task<StaffDto> CreateAsync(CreateStaffDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var clinicId = scope.ClinicId;
        var today = await ClinicTodayAsync(ct);

        var errors = new ValidationErrors()
            .RequireText(request.FullName, "fullName", 200)
            .RequireText(request.JobTitle, "jobTitle", 100)
            .RequireText(request.Notes, "notes", 1000, required: false);
        var salary = request.MonthlySalaryEgp ?? 0m;
        RequireSalary(errors, salary);
        var hiredOn = request.HiredOn ?? today;
        errors.Require(hiredOn <= today.AddDays(1), "hiredOn", "hiredOn cannot be more than one day in the future.");
        var phone = NormalizedPhone(errors, request.Phone);
        errors.ThrowIfAny();

        var now = clock.GetUtcNow().UtcDateTime;
        var staff = new StaffMember
        {
            ClinicId = clinicId,
            FullName = request.FullName!.Trim(),
            JobTitle = request.JobTitle!.Trim(),
            Phone = phone,
            MonthlySalaryEgp = salary,
            HiredOn = hiredOn,
            Status = StaffStatus.Active,
            Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.StaffMembers.Add(staff);

        // The first salary is history too: the record and its salary start on the hiring date.
        db.StaffSalaryHistories.Add(new StaffSalaryHistory
        {
            ClinicId = clinicId,
            StaffMemberId = staff.Id,
            EffectiveFrom = hiredOn,
            MonthlySalaryEgp = salary,
            ChangedByUserId = current.Id,
            CreatedAt = now,
        });

        db.ClinicAuditLog.Add(ClinicAudit.Record(clinicId, current.Id, ClinicAudit.StaffEntity, staff.Id, "created", now, after: Snapshot(staff)));

        await db.SaveChangesAsync(ct);
        return ToDto(staff);
    }

    public async Task<StaffDto> UpdateAsync(Guid id, UpdateStaffDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var staff = await RequireStaffAsync(id, ct);
        await RequireMayTouchAsync(staff, ct);
        var today = await ClinicTodayAsync(ct);
        var before = Snapshot(staff);

        var errors = new ValidationErrors()
            .RequireText(request.FullName, "fullName", 200, required: request.FullName is not null)
            .RequireText(request.JobTitle, "jobTitle", 100, required: request.JobTitle is not null)
            .RequireText(request.Notes, "notes", 1000, required: false);
        if (request.MonthlySalaryEgp is { } salary)
        {
            RequireSalary(errors, salary);
        }

        if (request.HiredOn is { } hiredOn)
        {
            errors.Require(hiredOn <= today.AddDays(1), "hiredOn", "hiredOn cannot be more than one day in the future.");
            errors.Require(staff.EndedOn is null || hiredOn <= staff.EndedOn, "hiredOn", "hiredOn cannot be after the day work ended.");
        }

        var phone = request.Phone is null ? staff.Phone : NormalizedPhone(errors, request.Phone);
        errors.ThrowIfAny();

        var now = clock.GetUtcNow().UtcDateTime;
        if (request.FullName is not null)
        {
            staff.FullName = request.FullName.Trim();
        }

        if (request.JobTitle is not null)
        {
            staff.JobTitle = request.JobTitle.Trim();
        }

        staff.Phone = phone;
        if (request.HiredOn is { } newHiredOn && newHiredOn != staff.HiredOn)
        {
            // The first salary row is the salary on the hiring date, so it moves with the date. A row already on the new
            // date wins: two rows cannot share an effective date.
            var first = await db.StaffSalaryHistories
                .FirstOrDefaultAsync(h => h.StaffMemberId == staff.Id && h.EffectiveFrom == staff.HiredOn, ct);
            var taken = await db.StaffSalaryHistories
                .AnyAsync(h => h.StaffMemberId == staff.Id && h.EffectiveFrom == newHiredOn, ct);
            if (first is not null && !taken)
            {
                first.EffectiveFrom = newHiredOn;
            }

            staff.HiredOn = newHiredOn;
        }

        if (request.Notes is not null)
        {
            staff.Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        }

        if (request.MonthlySalaryEgp is { } newSalary && newSalary != staff.MonthlySalaryEgp)
        {
            staff.MonthlySalaryEgp = newSalary;

            // One row per effective date: a second change on the same day rewrites that day's row instead of inserting a
            // second one. The audit entry below still records the change. A row moved to today earlier in this request
            // (hiredOn set to today as well) is only in the change tracker, so the local view is checked too.
            var sameDay = await db.StaffSalaryHistories
                .FirstOrDefaultAsync(h => h.StaffMemberId == staff.Id && h.EffectiveFrom == today, ct)
                ?? db.StaffSalaryHistories.Local.FirstOrDefault(h => h.StaffMemberId == staff.Id && h.EffectiveFrom == today);
            if (sameDay is null)
            {
                db.StaffSalaryHistories.Add(new StaffSalaryHistory
                {
                    ClinicId = staff.ClinicId,
                    StaffMemberId = staff.Id,
                    EffectiveFrom = today,
                    MonthlySalaryEgp = newSalary,
                    ChangedByUserId = current.Id,
                    CreatedAt = now,
                });
            }
            else
            {
                sameDay.MonthlySalaryEgp = newSalary;
                sameDay.ChangedByUserId = current.Id;
                sameDay.CreatedAt = now;
            }
        }

        staff.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(staff.ClinicId, current.Id, ClinicAudit.StaffEntity, staff.Id, "updated", now, before, Snapshot(staff)));
        await db.SaveChangesAsync(ct);
        return ToDto(staff);
    }

    /// <summary>Work ended: the record stays, with its history, and nothing about advances is touched (there are none yet).</summary>
    public async Task<StaffDto> EndAsync(Guid id, EndStaffDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var staff = await RequireStaffAsync(id, ct);
        await RequireMayTouchAsync(staff, ct);
        var today = await ClinicTodayAsync(ct);
        var endedOn = request.EndedOn ?? today;

        new ValidationErrors()
            .Require(endedOn >= staff.HiredOn, "endedOn", "endedOn cannot be before hiredOn.")
            .Require(endedOn <= today.AddDays(1), "endedOn", "endedOn cannot be more than one day in the future.")
            .RequireText(request.Reason, "reason", 500, required: false)
            .ThrowIfAny();

        var before = Snapshot(staff);
        var now = clock.GetUtcNow().UtcDateTime;
        staff.EndedOn = endedOn;
        staff.Status = StaffStatus.Left;
        staff.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            staff.ClinicId,
            current.Id,
            ClinicAudit.StaffEntity,
            staff.Id,
            "ended",
            now,
            before,
            Snapshot(staff),
            string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim()));

        await db.SaveChangesAsync(ct);
        return ToDto(staff);
    }

    public async Task<StaffDto> ReactivateAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var staff = await RequireStaffAsync(id, ct);
        await RequireMayTouchAsync(staff, ct);

        var before = Snapshot(staff);
        var now = clock.GetUtcNow().UtcDateTime;
        staff.EndedOn = null;
        staff.Status = StaffStatus.Active;
        staff.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(staff.ClinicId, current.Id, ClinicAudit.StaffEntity, staff.Id, "reactivated", now, before, Snapshot(staff)));
        await db.SaveChangesAsync(ct);
        return ToDto(staff);
    }

    /// <summary>Point a staff record at the account that person signs in with. A membership of another clinic is not found.</summary>
    public async Task<StaffDto> LinkAsync(Guid id, LinkStaffDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var staff = await RequireStaffAsync(id, ct);
        await RequireMayTouchAsync(staff, ct);
        var clinicId = staff.ClinicId;

        if (request.MembershipId is not { } membershipId)
        {
            throw ApiException.Validation("membershipId", "membershipId is required.");
        }

        // Memberships carry no clinic query filter, so the clinic is checked here, explicitly. Never by id alone.
        var membership = await db.Memberships.FirstOrDefaultAsync(m => m.Id == membershipId && m.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();

        // The same two roles the linkable list offers: a patient's membership is not a team account.
        if (membership.Role != UserRole.Doctor && membership.Role != UserRole.ClinicStaff)
        {
            throw ApiException.Validation("membershipId", "Only a doctor or a clinic staff account can be linked to the team.");
        }

        if (staff.MembershipId == membershipId)
        {
            throw new ApiException(ErrorCodes.StaffLinkExists);
        }

        var takenByAnother = await db.StaffMembers
            .AnyAsync(s => s.ClinicId == clinicId && s.Id != staff.Id && s.MembershipId == membershipId, ct);
        if (takenByAnother)
        {
            throw new ApiException(ErrorCodes.StaffLinkExists);
        }

        var before = Snapshot(staff);
        var now = clock.GetUtcNow().UtcDateTime;
        staff.MembershipId = membership.Id;
        staff.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(staff.ClinicId, current.Id, ClinicAudit.StaffEntity, staff.Id, "linked", now, before, Snapshot(staff)));
        await db.SaveChangesAsync(ct);
        return ToDto(staff);
    }

    public async Task<StaffDto> UnlinkAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var staff = await RequireStaffAsync(id, ct);
        await RequireMayTouchAsync(staff, ct);

        var before = Snapshot(staff);
        var now = clock.GetUtcNow().UtcDateTime;
        staff.MembershipId = null;
        staff.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(staff.ClinicId, current.Id, ClinicAudit.StaffEntity, staff.Id, "unlinked", now, before, Snapshot(staff)));
        await db.SaveChangesAsync(ct);
        return ToDto(staff);
    }

    /// <summary>
    /// Remove a person's membership of this clinic. Only the membership goes: the staff record, its salary history, its
    /// advances, its attendance and every record or appointment the person wrote stay exactly as they are, so the clinic
    /// keeps its history and its books. The login goes with the membership: the sessions that answered for this clinic
    /// are revoked here, and the access token stops answering because the membership it names is gone.
    /// </summary>
    public async Task RemoveMembershipAsync(Guid userId, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var membership = await db.Memberships.FirstOrDefaultAsync(m => m.UserId == userId && m.ClinicId == scope.ClinicId, ct)
            ?? throw ApiException.NotFound();
        await RequireMayTouchAsync(membership, ct);
        await RemoveMembershipCoreAsync(membership, "userId", ct);
    }

    /// <summary>
    /// The same removal, asked for from the staff record the team screen shows. A record with no login has nothing to
    /// remove, and says so instead of failing quietly.
    /// </summary>
    public async Task RemoveMembershipOfStaffAsync(Guid staffId, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamEdit, ct);
        var staff = await RequireStaffAsync(staffId, ct);
        if (staff.MembershipId is not { } membershipId)
        {
            throw ApiException.Unprocessable("id", "This person has no login on this clinic.", "ليس لهذا الشخص حساب دخول في هذه العيادة.");
        }

        var membership = await db.Memberships.FirstOrDefaultAsync(m => m.Id == membershipId && m.ClinicId == staff.ClinicId, ct)
            ?? throw ApiException.NotFound();
        await RequireMayTouchAsync(membership, ct);
        await RemoveMembershipCoreAsync(membership, "id", ct);
    }

    private async Task RemoveMembershipCoreAsync(Membership membership, string field, CancellationToken ct)
    {
        var clinicId = membership.ClinicId;
        var userId = membership.UserId;

        // Taking your own membership away locks you out of the screen that would put it back.
        if (userId == current.Id)
        {
            throw ApiException.Unprocessable(field, "You cannot remove your own membership.", "لا يمكنك إزالة عضويتك من العيادة.");
        }

        // A clinic with no admin left cannot add one back, so the last one stays.
        if (membership.IsClinicAdmin
            && await db.Memberships.CountAsync(m => m.ClinicId == clinicId && m.IsClinicAdmin, ct) <= 1)
        {
            throw new ApiException(
                ErrorCodes.LastAdmin,
                "A clinic needs one admin. Give the role to someone else first.",
                "تحتاج العيادة إلى مدير واحد على الأقل. أعطِ الصلاحية لشخص آخر أولًا.");
        }

        // A doctor's patients are booked against his slots: losing the membership would leave them with nobody.
        var now = clock.GetUtcNow().UtcDateTime;
        var doctorId = await db.Doctors.Where(d => d.UserId == userId && d.ClinicId == clinicId)
            .Select(d => (Guid?)d.Id).FirstOrDefaultAsync(ct);
        if (doctorId is { } id)
        {
            var booked = await db.Appointments.CountAsync(
                a => a.Slot!.DoctorId == id
                    && a.Slot.StartsAt >= now
                    && (a.Status == AppointmentStatus.Pending
                        || a.Status == AppointmentStatus.Confirmed
                        || a.Status == AppointmentStatus.CheckedIn), ct);
            if (booked > 0)
            {
                throw new ApiException(
                    ErrorCodes.MemberHasAppointments,
                    $"This doctor still has {booked} appointment(s) booked. Cancel or move them first.",
                    $"لا يزال لدى هذا الطبيب مواعيد محجوزة، وعددها: {booked}. ألغِها أو انقلها أولًا.");
            }

            // A doctor the clinic has taken off stops being bookable in the same breath: his card leaves the public
            // list, and the empty slots he was still offering are withdrawn so no patient can book a doctor who is
            // no longer here. Slots a patient already booked are not touched - there are none left, by the check above.
            var doctor = await db.Doctors.FirstAsync(d => d.Id == id, ct);
            doctor.IsPublished = false;
            var openSlots = await db.Slots
                .Where(s => s.DoctorId == id && s.StartsAt >= now && !db.Appointments.Any(a => a.SlotId == s.Id))
                .ToListAsync(ct);
            db.Slots.RemoveRange(openSlots);

            // A slot whose only booking was cancelled still sits in this doctor's day. It stays in the books - the
            // cancelled appointment is history - but it is blocked, so the staff cannot book anyone onto a doctor the
            // clinic has taken off.
            var cancelledOnly = await db.Slots
                .Where(s => s.DoctorId == id && s.StartsAt >= now
                    && db.Appointments.Any(a => a.SlotId == s.Id)
                    && !db.Appointments.Any(a => a.SlotId == s.Id
                        && (a.Status == AppointmentStatus.Pending
                            || a.Status == AppointmentStatus.Confirmed
                            || a.Status == AppointmentStatus.CheckedIn)))
                .ToListAsync(ct);
            foreach (var slot in cancelledOnly)
            {
                slot.Status = SlotStatus.Blocked;
            }
        }

        var staff = await db.StaffMembers.FirstOrDefaultAsync(s => s.ClinicId == clinicId && s.MembershipId == membership.Id, ct);
        if (staff is not null)
        {
            // The staff row stays, it just stops pointing at a membership that no longer exists.
            var before = Snapshot(staff);
            staff.MembershipId = null;
            staff.UpdatedAt = now;
            db.ClinicAuditLog.Add(ClinicAudit.Record(clinicId, current.Id, ClinicAudit.StaffEntity, staff.Id, "membershipRemoved", now, before, Snapshot(staff)));
        }

        // The same row the console writes when a platform admin takes someone off a clinic.
        db.ClinicAuditLog.Add(ClinicAudit.Record(clinicId, current.Id, ClinicAudit.MembershipEntity, userId, "removed", now,
            new { userId, role = membership.Role.ToString(), isClinicAdmin = membership.IsClinicAdmin },
            new { removed = true }));

        // A doctor who leaves the team keeps his doctor row, so nothing cascades to his Google Calendar connection: it
        // goes here, and the grant is revoked at Google, in the same save as the membership.
        if (doctorId is { } leaving)
        {
            await DoctorCalendarCleanup.RemoveAsync(db, calendarProtector, google, logger, leaving, clinicId, ct);
        }

        db.Memberships.Remove(membership);
        await db.RefreshTokens.Where(t => t.UserId == userId && t.ClinicId == clinicId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Memberships of this clinic that no staff record points at yet: who could be linked.</summary>
    public async Task<List<LinkableMembershipDto>> LinkableAsync(CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var clinicId = scope.ClinicId;

        var linked = db.StaffMembers
            .Where(s => s.ClinicId == clinicId && s.MembershipId != null)
            .Select(s => s.MembershipId!.Value);

        var rows = await db.Memberships
            .Where(m => m.ClinicId == clinicId
                && (m.Role == UserRole.Doctor || m.Role == UserRole.ClinicStaff)
                && !linked.Contains(m.Id))
            .Select(m => new
            {
                MembershipId = m.Id,
                UserId = m.UserId,
                FullName = m.User!.FullName ?? "",
                Phone = m.User!.Phone,
                Role = m.Role,
            })
            .ToListAsync(ct);

        return rows
            .OrderBy(r => r.FullName, StringComparer.CurrentCulture)
            .Select(r => new LinkableMembershipDto(r.MembershipId, r.UserId, r.FullName, r.Phone, r.Role.ToString()))
            .ToList();
    }

    public async Task<List<SalaryHistoryDto>> SalaryHistoryAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var staff = await RequireStaffAsync(id, ct);

        return await db.StaffSalaryHistories
            .Where(h => h.ClinicId == staff.ClinicId && h.StaffMemberId == staff.Id)
            .OrderBy(h => h.EffectiveFrom).ThenBy(h => h.CreatedAt)
            .Select(h => new SalaryHistoryDto(h.Id, h.EffectiveFrom, h.MonthlySalaryEgp, h.ChangedByUserId, h.CreatedAt))
            .ToListAsync(ct);
    }

    public async Task<List<AuditEntryDto>> AuditAsync(Guid id, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.TeamView, ct);
        var staff = await RequireStaffAsync(id, ct);

        return await db.ClinicAuditLog
            .Where(a => a.ClinicId == staff.ClinicId && a.Entity == ClinicAudit.StaffEntity && a.EntityId == staff.Id)
            .OrderByDescending(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new AuditEntryDto(a.Id, a.ActorUserId, a.Action, a.Reason, a.BeforeJson, a.AfterJson, a.CreatedAt))
            .ToListAsync(ct);
    }

    // An admin's record is the owner's. Changing it, ending it, linking or unlinking it, or removing the membership it
    // points at, needs the admin flag itself and not team.edit (Ahmed, Dec 19, 2026): a member the owner trusted with the
    // team screen must not be able to touch the owner's own row. Everyone else's record is team.edit's.
    private async Task RequireMayTouchAsync(StaffMember staff, CancellationToken ct)
    {
        if (staff.MembershipId is not { } membershipId)
        {
            return;
        }

        var isAdminRecord = await db.Memberships.AsNoTracking()
            .AnyAsync(m => m.Id == membershipId && m.ClinicId == staff.ClinicId && m.IsClinicAdmin, ct);
        if (isAdminRecord && !scope.IsClinicAdmin)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }
    }

    private Task RequireMayTouchAsync(Membership membership, CancellationToken ct)
    {
        if (membership.IsClinicAdmin && !scope.IsClinicAdmin)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        return Task.CompletedTask;
    }

    // A record of another clinic is not found, never forbidden: the id must not tell anyone it exists.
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

    private static void RequireSalary(ValidationErrors errors, decimal salary)
    {
        errors.Require(salary >= 0, "monthlySalaryEgp", "monthlySalaryEgp cannot be negative.");
        errors.Require(decimal.Round(salary, 2) == salary, "monthlySalaryEgp", "monthlySalaryEgp has at most two decimals.");
        // A paid payslip writes its net as an expense without passing ExpenseService's own check, and the cash close
        // reads it, so a mistyped salary would break the close the same way: it carries the same one-million cap (C5).
        errors.Require(salary <= 1_000_000m, "monthlySalaryEgp", "monthlySalaryEgp is too large.");
    }

    private static string? NormalizedPhone(ValidationErrors errors, string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
        {
            return null;
        }

        if (!PhoneNumber.TryNormalize(phone, out var normalized))
        {
            errors.Add("phone", "phone must be an Egyptian mobile number.");
            return null;
        }

        return normalized;
    }

    private static StaffStatus ParseStatus(string status) => status.Trim().ToLowerInvariant() switch
    {
        "active" => StaffStatus.Active,
        "left" => StaffStatus.Left,
        _ => throw ApiException.Validation("status", "status must be Active or Left."),
    };

    // Only the fields the endpoints already return: an audit row is not a place to learn something the screen hides.
    private static object Snapshot(StaffMember staff) => new
    {
        staff.FullName,
        staff.JobTitle,
        staff.Phone,
        staff.MonthlySalaryEgp,
        staff.HiredOn,
        staff.EndedOn,
        Status = staff.Status.ToString(),
        staff.MembershipId,
        staff.Notes,
    };

    private static StaffDto ToDto(StaffMember staff) => new(
        staff.Id,
        staff.FullName,
        staff.JobTitle,
        staff.Phone,
        staff.MonthlySalaryEgp,
        staff.HiredOn,
        staff.EndedOn,
        staff.Status.ToString(),
        staff.MembershipId,
        staff.Notes,
        staff.CreatedAt,
        staff.UpdatedAt);
}
