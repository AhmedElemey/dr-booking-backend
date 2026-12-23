using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Appointments;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Family;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Me;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Dashboard;

/// <summary>A visit the clinic never closed, as the desk sees it in the list that asks about it.</summary>
public sealed record OpenVisitDto(
    Guid Id,
    Guid DoctorId,
    string DoctorName,
    Guid PatientUserId,
    string PatientName,
    string PatientPhone,
    DateTime StartsAt,
    AppointmentStatus Status,
    Guid? ServiceId,
    string? ServiceName,
    // The member the visit is for, when the account booked it for one: the desk needs the name on the card, not the
    // account holder's (Ahmed, Dec 22, 2026).
    FamilyMemberRefDto? FamilyMember = null);

/// <summary>A visit whose doctor asked for the patient to come back, and who has no booking for it yet (F4).</summary>
public sealed record DueBackVisitDto(
    Guid Id,
    Guid DoctorId,
    string DoctorName,
    Guid PatientUserId,
    string PatientName,
    string PatientPhone,
    // The clinic-local date the doctor set on the visit that closed.
    DateOnly DueBackOn,
    int? FollowUpDays,
    // Negative once the date has passed: the desk reads "3 days late" without doing arithmetic.
    int DaysFromToday,
    Guid? ServiceId,
    string? ServiceName,
    FamilyMemberRefDto? FamilyMember = null);

[ApiController]
[Route("api/v1/dashboard/appointments")]
[Authorize(Roles = Roles.Dashboard)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardAppointmentsController(AppointmentService appointments, DashboardScope scope, MoonlightDbContext db, Language lang, PermissionService permissions, TimeProvider clock) : ControllerBase
{
    /// <summary>List appointments in scope (doctor: own; staff: whole clinic), ordered by slot start. <c>from</c>/<c>to</c> are clinic-local dates, inclusive.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<DashboardAppointmentDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PagedResult<DashboardAppointmentDto>> List(
        Guid? doctorId, AppointmentStatus? status, DateOnly? from, DateOnly? to, int? page, int? pageSize, CancellationToken ct) =>
        appointments.DashboardListAsync(doctorId, status, from, to, PageRequest.Create(page, pageSize), ct);

    /// <summary>
    /// Account-deletion cancellations the clinic still has to act on: the visits that are still to come and the ones of
    /// the last seven days. The window is the rule, not a screen's preference, so it is applied here: a clinic that has
    /// not opened the strip for a month would otherwise page through old rows to find today's.
    /// </summary>
    [HttpGet("deletion-notices")]
    [ProducesResponseType(typeof(List<AppointmentDeletionNoticeDto>), StatusCodes.Status200OK)]
    public Task<List<AppointmentDeletionNoticeDto>> DeletionNotices(CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-7);
        return (from notice in db.ClinicAuditLog.AsNoTracking()
                join appointment in scope.Appointments().AsNoTracking() on notice.EntityId equals appointment.Id
                where notice.ClinicId == appointment.ClinicId && notice.Entity == DeletedPatientHistory.NoticeEntity
                      && notice.Action == DeletedPatientHistory.NoticeAction
                      && appointment.Slot!.StartsAt >= since
                orderby notice.CreatedAt descending, notice.Id
                select new AppointmentDeletionNoticeDto(
                    appointment.Id,
                    appointment.Slot!.DoctorId,
                    lang.Pick(appointment.Slot!.Doctor!.NameAr, appointment.Slot!.Doctor!.NameEn),
                    appointment.Slot!.StartsAt,
                    notice.CreatedAt))
            .Take(20).ToListAsync(ct);
    }

    /// <summary>
    /// The visits the clinic left open: one still checked in or in progress from an earlier day, and a confirmed one whose
    /// day has passed without the patient ever being checked in. The line is the end of the day in Cairo time, and nothing
    /// here closes anything: reception opens the visit and closes it, or records a no-show (Ahmed, Dec 22, 2026).
    /// Reception and the clinic admin only; a doctor's own day is the agenda, not this list.
    /// </summary>
    [HttpGet("~/api/v1/dashboard/visits/open")]
    // Reception and the clinic admin: the same gate as the clinic's own admin screens, which also lets in the doctor who
    // administers the clinic and keeps out a plain doctor, whose own day is the agenda.
    [Authorize(Policy = ClinicAdminOrStaffPolicy.Name)]
    [ProducesResponseType(typeof(List<OpenVisitDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    public async Task<List<OpenVisitDto>> OpenVisits(CancellationToken ct)
    {
        var zone = ClinicTime.FindZone(Clinic.DefaultTimezone);
        var startOfToday = ClinicTime.StartOfDayUtc(ClinicTime.LocalDate(clock.GetUtcNow().UtcDateTime, zone), zone);
        var rows = await scope.Appointments().AsNoTracking()
            .Where(a => a.Slot!.StartsAt < startOfToday)
            .Where(a => a.Status == AppointmentStatus.CheckedIn || a.Status == AppointmentStatus.InProgress
                || (a.Status == AppointmentStatus.Confirmed && a.CheckedInAt == null))
            .OrderBy(a => a.Slot!.StartsAt).ThenBy(a => a.Id)
            .Take(500)
            .Select(a => new
            {
                a.Id,
                a.Slot!.DoctorId,
                DoctorNameAr = a.Slot!.Doctor!.NameAr,
                DoctorNameEn = a.Slot!.Doctor!.NameEn,
                a.PatientUserId,
                PatientName = a.Patient!.FullName,
                a.Patient!.Phone,
                a.Patient!.IsActive,
                a.Slot!.StartsAt,
                a.Status,
                a.ServiceId,
                ServiceNameAr = a.Service == null ? null : a.Service.NameAr,
                ServiceNameEn = a.Service == null ? null : a.Service.NameEn,
                a.FamilyMemberId,
                FamilyName = a.FamilyMember == null ? null : a.FamilyMember.FullName,
                FamilyRelation = a.FamilyMember == null ? (FamilyRelation?)null : a.FamilyMember.Relation,
            })
            .ToListAsync(ct);
        // F1: the desk sees the number only if the clinic gave it patients.phone.
        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        return rows.Select(r => new OpenVisitDto(
            r.Id,
            r.DoctorId,
            lang.Pick(r.DoctorNameAr, r.DoctorNameEn),
            r.PatientUserId,
            r.PatientName ?? "",
            PatientPhoneField.For(r.Phone, r.IsActive, phoneVisible),
            r.StartsAt,
            r.Status,
            r.ServiceId,
            lang.PickOptional(r.ServiceNameAr, r.ServiceNameEn),
            r.FamilyMemberId is { } memberId && r.FamilyName is { } memberName && r.FamilyRelation is { } relation
                ? new FamilyMemberRefDto(memberId, memberName, relation)
                : null)).ToList();
    }

    /// <summary>
    /// The patients due back: visits whose doctor set a follow-up that falls in the next 30 days or was missed in the
    /// last 30, and whose patient has no booking on or after that date yet (F4). Ordered by the date, latest missed
    /// first, so the desk works the overdue ones before the ones still to come.
    /// </summary>
    /// <remarks>
    /// Both sides of today: the next 30 days, so the desk can book a patient before they are late, and the last 30, so
    /// nobody who was missed is dropped. A cancelled visit never appears, whatever follow-up it carried before it was
    /// cancelled.
    ///
    /// The "already booked" test is a clinic-local date comparison, and a local date cannot be compared to a UTC
    /// instant in SQL without the clinic's offset at that date (Cairo observes daylight saving), so the candidate rows
    /// and the patients' later bookings are read in two bounded queries and the rule is applied here.
    /// </remarks>
    [HttpGet("~/api/v1/dashboard/visits/due-back")]
    [RequireFeature(FeatureKeys.FollowUpVisits)]
    // The same gate as the open-visits card: reception and the clinic admin, not a plain doctor, whose own day is the agenda.
    [Authorize(Policy = ClinicAdminOrStaffPolicy.Name)]
    [ProducesResponseType(typeof(List<DueBackVisitDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    public async Task<List<DueBackVisitDto>> DueBack(CancellationToken ct)
    {
        var zone = ClinicTime.FindZone(Clinic.DefaultTimezone);
        var today = ClinicTime.LocalDate(clock.GetUtcNow().UtcDateTime, zone);
        var windowStart = today.AddDays(-30);
        var windowEnd = today.AddDays(30);
        var rows = await scope.Appointments().AsNoTracking()
            .Where(a => a.FollowUpOn != null && a.FollowUpOn >= windowStart && a.FollowUpOn <= windowEnd)
            // A cancelled visit is not a patient to ring back, whatever follow-up it carried.
            .Where(a => a.Status != AppointmentStatus.Cancelled)
            .OrderBy(a => a.FollowUpOn).ThenBy(a => a.Id)
            .Take(500)
            .Select(a => new
            {
                a.Id,
                a.Slot!.DoctorId,
                DoctorNameAr = a.Slot!.Doctor!.NameAr,
                DoctorNameEn = a.Slot!.Doctor!.NameEn,
                a.PatientUserId,
                PatientName = a.Patient!.FullName,
                a.Patient!.Phone,
                a.Patient!.IsActive,
                DueBackOn = a.FollowUpOn!.Value,
                a.FollowUpDays,
                a.ServiceId,
                ServiceNameAr = a.Service == null ? null : a.Service.NameAr,
                ServiceNameEn = a.Service == null ? null : a.Service.NameEn,
                a.FamilyMemberId,
                FamilyName = a.FamilyMember == null ? null : a.FamilyMember.FullName,
                FamilyRelation = a.FamilyMember == null ? (FamilyRelation?)null : a.FamilyMember.Relation,
            })
            .ToListAsync(ct);
        if (rows.Count == 0) return [];

        // Every booking of these patients from the earliest due date on, so "already booked on or after the due date"
        // is one date comparison per row and never a second request per patient.
        var patientIds = rows.Select(r => r.PatientUserId).Distinct().ToList();
        var earliestDue = rows.Min(r => r.DueBackOn);
        var earliestUtc = ClinicTime.StartOfDayUtc(earliestDue, zone);
        var bookings = await db.Appointments.AsNoTracking()
            .Where(b => patientIds.Contains(b.PatientUserId))
            .Where(b => b.Status != AppointmentStatus.Cancelled && b.Slot!.StartsAt >= earliestUtc)
            .Select(b => new { b.Id, b.PatientUserId, b.Slot!.StartsAt })
            .ToListAsync(ct);
        var booked = bookings
            .GroupBy(b => b.PatientUserId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(b => ClinicTime.LocalDate(b.StartsAt, zone)).ToList());

        // F1: the desk sees the number only if the clinic gave it patients.phone.
        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        return rows
            .Where(r => !(booked.TryGetValue(r.PatientUserId, out var dates) && dates.Any(d => d >= r.DueBackOn)))
            .Select(r => new DueBackVisitDto(
                r.Id,
                r.DoctorId,
                lang.Pick(r.DoctorNameAr, r.DoctorNameEn),
                r.PatientUserId,
                r.PatientName ?? "",
                PatientPhoneField.For(r.Phone, r.IsActive, phoneVisible),
                r.DueBackOn,
                r.FollowUpDays,
                r.DueBackOn.DayNumber - today.DayNumber,
                r.ServiceId,
                lang.PickOptional(r.ServiceNameAr, r.ServiceNameEn),
                r.FamilyMemberId is { } memberId && r.FamilyName is { } memberName && r.FamilyRelation is { } relation
                    ? new FamilyMemberRefDto(memberId, memberName, relation)
                    : null))
            .OrderBy(r => r.DueBackOn).ThenBy(r => r.Id)
            .ToList();
    }

    /// <summary>Appointment detail including the patient's name and phone.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<DashboardAppointmentDto> Get(Guid id, CancellationToken ct) => appointments.GetDashboardAsync(id, ct);

    /// <summary>Book on behalf of a phone-in patient (found or created by phone). Exempt from patient booking limits and lead time.</summary>
    /// <remarks>A phone that belongs to a doctor or staff user books on that person's own account.</remarks>
    [HttpPost]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Book(DashboardBookAppointmentDto request, CancellationToken ct)
    {
        var created = await appointments.DashboardBookAsync(request, ct);
        return Created($"/api/v1/dashboard/appointments/{created.Id}", created);
    }

    /// <summary>Move an appointment to another open slot of the same doctor.</summary>
    /// <remarks>A slot of another doctor is 409 SLOT_OTHER_DOCTOR, so the desk is told which doctor's day the slot came from.</remarks>
    [HttpPost("{id:guid}/reschedule")]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DashboardAppointmentDto> Reschedule(Guid id, RescheduleAppointmentDto request, CancellationToken ct) =>
        appointments.DashboardRescheduleAsync(id, request, ct);

    /// <summary>Cancel an appointment before it starts (cancelledBy = Clinic). The patient is notified.</summary>
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DashboardAppointmentDto> Cancel(Guid id, CancelAppointmentDto? request, CancellationToken ct) =>
        appointments.DashboardCancelAsync(id, request?.Reason, ct);

    /// <summary>Today's live queue in scope, ordered: with the doctor, checked-in by arrival, then upcoming. Requires the liveQueue feature.</summary>
    [HttpGet("queue")]
    [RequireFeature(FeatureKeys.LiveQueue)]
    [ProducesResponseType(typeof(IReadOnlyList<DashboardQueueEntryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<IReadOnlyList<DashboardQueueEntryDto>> Queue(Guid? doctorId, CancellationToken ct) => appointments.QueueAsync(doctorId, ct);

    /// <summary>Check a patient in on the day of their visit (Confirmed to CheckedIn). Requires the liveQueue feature.</summary>
    [HttpPost("{id:guid}/check-in")]
    [RequireFeature(FeatureKeys.LiveQueue)]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DashboardAppointmentDto> CheckIn(Guid id, CancellationToken ct) => appointments.CheckInAsync(id, ct);

    /// <summary>Start a checked-in visit (CheckedIn to InProgress). One patient per doctor at a time. Requires the liveQueue feature.</summary>
    [HttpPost("{id:guid}/start")]
    [RequireFeature(FeatureKeys.LiveQueue)]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DashboardAppointmentDto> Start(Guid id, CancellationToken ct) => appointments.StartAsync(id, ct);
    /// <summary>Approve a Pending booking. The patient is notified that the visit is confirmed.</summary>
    [HttpPost("{id:guid}/approve")]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DashboardAppointmentDto> Approve(Guid id, CancellationToken ct) =>
        appointments.DashboardApproveAsync(id, ct);

    /// <summary>Reject a Pending booking (cancelledBy = Clinic). The slot is freed and the patient is notified.</summary>
    [HttpPost("{id:guid}/reject")]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DashboardAppointmentDto> Reject(Guid id, CancelAppointmentDto? request, CancellationToken ct) =>
        appointments.DashboardRejectAsync(id, request?.Reason, ct);

    /// <summary>Mark a started appointment Completed, with the doctor's follow-up in days when the dashboard sends one.</summary>
    [HttpPost("{id:guid}/complete")]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DashboardAppointmentDto> Complete(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CompleteAppointmentDto? request,
        CancellationToken ct) => appointments.CompleteAsync(id, request, ct);

    /// <summary>Mark a started appointment NoShow, with the desk's reason when it sends one (picklist code plus free text).</summary>
    [HttpPost("{id:guid}/no-show")]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DashboardAppointmentDto> NoShow(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] NoShowRequestDto? request,
        CancellationToken ct) => appointments.NoShowAsync(id, request, ct);

    /// <summary>Correct a mistaken Completed/NoShow within 24 hours of closing the visit. Clinic admin or the visit's own doctor only (403 for reception). Audit-logged; nothing is refunded.</summary>
    [HttpPost("{id:guid}/correct-status")]
    [ProducesResponseType(typeof(DashboardAppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DashboardAppointmentDto> CorrectStatus(Guid id, CorrectStatusDto request, CancellationToken ct) =>
        appointments.CorrectStatusAsync(id, request, ct);
}
