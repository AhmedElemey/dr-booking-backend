using System.Globalization;
using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Appointments;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Leaves;

/// <summary>
/// One leave of one doctor: the days away, the clinic's own reason, and the cancellation when it was called off. A leave
/// that was cancelled keeps its row and its note, so the doctor's calendar can be read backwards.
/// </summary>
public sealed record DoctorLeaveDto(
    Guid Id,
    Guid DoctorId,
    DateOnly FromDate,
    DateOnly ToDate,
    string? Reason,
    bool IsActive,
    Guid CreatedByUserId,
    DateTime CreatedAt,
    Guid? CancelledByUserId,
    DateTime? CancelledAt,
    string? CancelNote);

/// <summary>The same leave with the doctor it belongs to, for the clinic's list of every doctor's leaves.</summary>
public sealed record ClinicDoctorLeaveDto(
    Guid Id,
    Guid DoctorId,
    string DoctorNameAr,
    string DoctorNameEn,
    DateOnly FromDate,
    DateOnly ToDate,
    string? Reason,
    bool IsActive,
    DateTime CreatedAt,
    DateTime? CancelledAt,
    string? CancelNote);

/// <summary>The days the doctor is away, both inclusive, in the clinic's timezone. The reason is optional.</summary>
public sealed record CreateDoctorLeaveDto(DateOnly? FromDate, DateOnly? ToDate, string? Reason);

/// <summary>Why the leave was called off. Optional.</summary>
public sealed record CancelDoctorLeaveDto(string? Note);

/// <summary>
/// The question every booking path asks: is this doctor away on this clinic day? It reads the table directly so the
/// booking code does not depend on the service that writes the leaves, and a cancelled leave never answers yes.
/// </summary>
public static class DoctorLeaveGuard
{
    public static Task<bool> IsOnLeaveAsync(MoonlightDbContext db, Guid doctorId, DateOnly date, CancellationToken ct) =>
        db.DoctorLeaves.AsNoTracking()
            .AnyAsync(l => l.DoctorId == doctorId && l.CancelledAt == null && l.FromDate <= date && l.ToDate >= date, ct);
}

/// <summary>
/// A doctor's days away from the clinic (doctorLeave). The clinic admin manages every doctor's leaves; a doctor manages
/// his own and nothing else; reception is refused. A leave closes the doctor's own calendar only: the slots on its days
/// are not bookable, the public slots answer leaves them out and names the day, and the bookings already made there stay
/// until the clinic cancels or moves them through the ordinary appointment routes.
/// </summary>
public sealed class DoctorLeaveService(
    MoonlightDbContext db,
    CurrentUser current,
    DashboardScope scope,
    AppointmentMapper mapper,
    FeatureService features,
    PermissionService permissions,
    TimeProvider clock)
{
    public const int MaxDays = 180;
    public const int MaxReasonLength = 300;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The clinic days this doctor is away inside a window, for the slot listing, the booking guard and the repeat helper.
    /// Answers nothing while the switch is off, so every caller runs exactly as it did before the feature existed.
    /// </summary>
    public async Task<HashSet<DateOnly>> ActiveDatesAsync(Guid clinicId, Guid doctorId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (!features.IsEnabled(FeatureKeys.DoctorLeave, clinicId))
        {
            return [];
        }

        var rows = await db.DoctorLeaves.AsNoTracking()
            .Where(l => l.DoctorId == doctorId && l.CancelledAt == null && l.FromDate <= to && l.ToDate >= from)
            .Select(l => new { l.FromDate, l.ToDate })
            .ToListAsync(ct);
        var dates = new HashSet<DateOnly>();
        foreach (var row in rows)
        {
            var first = row.FromDate < from ? from : row.FromDate;
            var last = row.ToDate > to ? to : row.ToDate;
            for (var date = first; date <= last; date = date.AddDays(1))
            {
                dates.Add(date);
            }
        }

        return dates;
    }

    public async Task<List<DoctorLeaveDto>> ListAsync(Guid doctorId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        await RequireAccessAsync(doctorId, ct);
        var query = db.DoctorLeaves.AsNoTracking().Where(l => l.DoctorId == doctorId);
        if (from is { } first)
        {
            query = query.Where(l => l.ToDate >= first);
        }

        if (to is { } last)
        {
            query = query.Where(l => l.FromDate <= last);
        }

        var rows = await query.OrderBy(l => l.FromDate).ThenBy(l => l.Id).ToListAsync(ct);
        return rows.Select(ToDto).ToList();
    }

    /// <summary>Every doctor's leaves of the clinic, for the admin's own screen. Reception is refused.</summary>
    public async Task<List<ClinicDoctorLeaveDto>> ClinicListAsync(Guid? doctorId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        var clinicId = scope.ClinicId;
        var query = db.DoctorLeaves.AsNoTracking().Where(l => l.ClinicId == clinicId);
        if (doctorId is { } id)
        {
            query = query.Where(l => l.DoctorId == id);
        }

        if (from is { } first)
        {
            query = query.Where(l => l.ToDate >= first);
        }

        if (to is { } last)
        {
            query = query.Where(l => l.FromDate <= last);
        }

        var rows = await query.OrderBy(l => l.FromDate).ThenBy(l => l.Id).ToListAsync(ct);
        if (rows.Count == 0)
        {
            return [];
        }

        var doctorIds = rows.Select(l => l.DoctorId).Distinct().ToList();
        var doctors = await db.Doctors.AsNoTracking()
            .Where(d => doctorIds.Contains(d.Id))
            .Select(d => new { d.Id, d.NameAr, d.NameEn })
            .ToDictionaryAsync(d => d.Id, ct);

        return rows.Select(l =>
        {
            doctors.TryGetValue(l.DoctorId, out var doctor);
            return new ClinicDoctorLeaveDto(
                l.Id,
                l.DoctorId,
                doctor?.NameAr ?? "",
                doctor?.NameEn ?? "",
                l.FromDate,
                l.ToDate,
                l.Reason,
                l.CancelledAt is null,
                l.CreatedAt,
                l.CancelledAt,
                l.CancelNote);
        }).ToList();
    }

    public async Task<DoctorLeaveDto> CreateAsync(Guid doctorId, CreateDoctorLeaveDto request, CancellationToken ct)
    {
        await RequireAccessAsync(doctorId, ct);
        new ValidationErrors()
            .Require(request.FromDate is not null, "fromDate", "fromDate is required.")
            .Require(request.ToDate is not null, "toDate", "toDate is required.")
            .RequireText(request.Reason, "reason", MaxReasonLength, required: false)
            .ThrowIfAny();

        var from = request.FromDate!.Value;
        var to = request.ToDate!.Value;
        if (to < from)
        {
            throw ApiException.Validation("toDate", "toDate must not be before fromDate.");
        }

        if (to.DayNumber - from.DayNumber + 1 > MaxDays)
        {
            throw ApiException.Validation("toDate", $"A leave may span at most {MaxDays} days.");
        }

        var clinicId = scope.ClinicId;

        // Two overlapping leaves entered for the same doctor at the same moment must not both read "no overlap" and both
        // land, so the doctor's row is locked for the length of this transaction: the second call waits its turn, then
        // reads the leave the first one wrote and answers 409 (Ahmed, Dec 21, 2026). The lock is FOR NO KEY UPDATE, not
        // FOR UPDATE: this transaction never touches the doctor's key, and the weaker lock does not conflict with the
        // foreign-key checks that bookings and other writes take on the doctor's row, so entering a leave does not hold
        // up work that only references the doctor (Ahmed, Dec 21, 2026).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM doctors WHERE id = {0} FOR NO KEY UPDATE", [doctorId], ct);

        var overlapping = await db.DoctorLeaves.AsNoTracking()
            .AnyAsync(l => l.DoctorId == doctorId && l.CancelledAt == null && l.FromDate <= to && l.ToDate >= from, ct);
        if (overlapping)
        {
            throw new ApiException(ErrorCodes.LeaveOverlap);
        }

        var now = Now;
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        var leave = new DoctorLeave
        {
            ClinicId = clinicId,
            DoctorId = doctorId,
            FromDate = from,
            ToDate = to,
            Reason = reason,
            CreatedByUserId = current.Id,
            CreatedAt = now,
        };
        db.DoctorLeaves.Add(leave);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinicId, current.Id, ClinicAudit.DoctorLeaveEntity, leave.Id, ClinicAudit.DoctorLeaveCreatedAction, now,
            after: new { doctorId, from = Day(from), to = Day(to), reason },
            reason: reason));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDto(leave);
    }

    public async Task<DoctorLeaveDto> CancelAsync(Guid doctorId, Guid leaveId, CancelDoctorLeaveDto request, CancellationToken ct)
    {
        await RequireAccessAsync(doctorId, ct);
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > MaxReasonLength })
        {
            throw ApiException.Validation("note", $"note must be at most {MaxReasonLength} characters.");
        }

        var clinicId = scope.ClinicId;

        // Cancelling the same leave from two screens at once must cancel it once: the leave's own row is locked for the
        // length of this transaction, so the second caller waits, then reads the cancellation the first one wrote and is
        // refused instead of writing a second one over it (Ahmed, Dec 21, 2026).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM doctor_leaves WHERE id = {0} FOR UPDATE", [leaveId], ct);

        var leave = await db.DoctorLeaves
            .FirstOrDefaultAsync(l => l.Id == leaveId && l.DoctorId == doctorId && l.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();
        if (leave.CancelledAt is not null)
        {
            throw new ApiException(ErrorCodes.InvalidTransition, "This leave is already cancelled.", "هذه الإجازة ملغاة بالفعل.");
        }

        var now = Now;
        leave.CancelledByUserId = current.Id;
        leave.CancelledAt = now;
        leave.CancelNote = note;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinicId, current.Id, ClinicAudit.DoctorLeaveEntity, leave.Id, ClinicAudit.DoctorLeaveCancelledAction, now,
            before: new { from = Day(leave.FromDate), to = Day(leave.ToDate) },
            after: new { note },
            reason: note ?? leave.Reason));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDto(leave);
    }

    /// <summary>
    /// The doctor's bookings that already sit inside the leave: confirmed and pending, in the caller's scope, in the
    /// clinic's own days. They are left untouched; the admin cancels or moves each one through the ordinary routes.
    /// </summary>
    public async Task<List<DashboardAppointmentDto>> ConflictsAsync(Guid doctorId, Guid leaveId, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        var doctor = await scope.RequireDoctorAsync(doctorId, ct);
        features.Require(FeatureKeys.DoctorLeave, doctor.ClinicId);
        var leave = await db.DoctorLeaves.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == leaveId && l.DoctorId == doctorId && l.ClinicId == doctor.ClinicId, ct)
            ?? throw ApiException.NotFound();
        var zone = ClinicTime.FindZone(doctor.Clinic!.Timezone);
        var (start, end) = ClinicTime.DayRangeUtc(leave.FromDate, leave.ToDate, zone);
        var rows = await AppointmentMapper.WithDetails(scope.Appointments().AsNoTracking())
            .Where(a => a.Slot!.DoctorId == doctorId
                && (a.Status == AppointmentStatus.Confirmed || a.Status == AppointmentStatus.Pending)
                && a.Slot.StartsAt >= start && a.Slot.StartsAt < end)
            .OrderBy(a => a.Slot!.StartsAt).ThenBy(a => a.Id)
            .ToListAsync(ct);
        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        return rows.Select(a => mapper.ToDashboardDto(a, phoneVisible)).ToList();
    }

    // The clinic admin works every doctor's leaves; a doctor works his own. Reception reads the calendar but not this,
    // so the role is checked before the id: a refused caller learns nothing from a 404.
    // The switch is read last, once the doctor is scoped to the caller's clinic: another clinic's doctor answers 404
    // like every other route instead of FEATURE_DISABLED, and only the clinic's own doctor answers the switch
    // (Ahmed, Dec 21, 2026).
    private async Task<Doctor> RequireAccessAsync(Guid doctorId, CancellationToken ct)
    {
        var actsAsDoctor = scope.IsDoctor && !scope.IsClinicAdmin;
        if (!actsAsDoctor)
        {
            await scope.RequireClinicAdminAsync(ct);
        }

        var doctor = await scope.RequireDoctorAsync(doctorId, ct);
        features.Require(FeatureKeys.DoctorLeave, doctor.ClinicId);
        return doctor;
    }

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DoctorLeaveDto ToDto(DoctorLeave leave) => new(
        leave.Id,
        leave.DoctorId,
        leave.FromDate,
        leave.ToDate,
        leave.Reason,
        leave.CancelledAt is null,
        leave.CreatedByUserId,
        leave.CreatedAt,
        leave.CancelledByUserId,
        leave.CancelledAt,
        leave.CancelNote);
}

[ApiController]
[Route("api/v1/dashboard/doctors/{doctorId:guid}/leaves")]
[Authorize(Roles = Roles.Dashboard)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DoctorLeavesController(DoctorLeaveService leaves) : ControllerBase
{
    /// <summary>One doctor's leaves, cancelled ones included, newest last. The clinic admin, or the doctor for himself.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<DoctorLeaveDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<List<DoctorLeaveDto>> List(Guid doctorId, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        leaves.ListAsync(doctorId, from, to, ct);

    /// <summary>
    /// Block out a stretch of days for one doctor. 400 when the range is reversed or longer than 180 days, 409
    /// LEAVE_OVERLAP when it touches a leave that is still on. Existing bookings on the days are untouched.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(DoctorLeaveDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create(Guid doctorId, CreateDoctorLeaveDto request, CancellationToken ct)
    {
        var created = await leaves.CreateAsync(doctorId, request, ct);
        return Created($"/api/v1/dashboard/doctors/{doctorId}/leaves/{created.Id}", created);
    }

    /// <summary>Call the leave off. The row stays with its note and the doctor's days are bookable again.</summary>
    [HttpPost("{leaveId:guid}/cancel")]
    [ProducesResponseType(typeof(DoctorLeaveDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DoctorLeaveDto> Cancel(Guid doctorId, Guid leaveId, CancelDoctorLeaveDto? request, CancellationToken ct) =>
        leaves.CancelAsync(doctorId, leaveId, request ?? new CancelDoctorLeaveDto(null), ct);

    /// <summary>The doctor's confirmed and pending bookings inside the leave (the clinic admin only).</summary>
    [HttpGet("{leaveId:guid}/conflicts")]
    [ProducesResponseType(typeof(List<DashboardAppointmentDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<List<DashboardAppointmentDto>> Conflicts(Guid doctorId, Guid leaveId, CancellationToken ct) =>
        leaves.ConflictsAsync(doctorId, leaveId, ct);
}

[ApiController]
[Route("api/v1/dashboard/doctor-leaves")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.DoctorLeave)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class ClinicDoctorLeavesController(DoctorLeaveService leaves) : ControllerBase
{
    /// <summary>Every doctor's leaves of the clinic in a window (the clinic admin only).</summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<ClinicDoctorLeaveDto>), StatusCodes.Status200OK)]
    public Task<List<ClinicDoctorLeaveDto>> List(Guid? doctorId, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        leaves.ClinicListAsync(doctorId, from, to, ct);
}
