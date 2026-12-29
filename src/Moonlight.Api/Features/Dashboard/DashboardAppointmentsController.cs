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
            // D7: a visit belongs to an earlier day once its slot has ended, not once it has started. A slot that runs
            // past midnight (23:30 to 00:30) is still today's visit at 00:10, and an earlier day's from the next morning.
            .Where(a => a.Slot!.EndsAt <= startOfToday)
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
    /// last 30, and whose patient has not booked again since that visit (F4). Ordered oldest first, so the desk works
    /// the missed ones before the ones still to come.
    /// </summary>
    /// <remarks>
    /// A cancelled visit never appears, whatever follow-up it carried before it was cancelled.
    ///
    /// "Already booked" means a later visit at <b>this clinic</b> for the same patient — and the same family member, so a
    /// booking the account holder made for himself does not hide his child's follow-up. It is compared to the closing
    /// visit's own start, not to the suggested date: a patient who booked a few days earlier than the doctor suggested
    /// has still answered the follow-up. Both sides are UTC instants, so no timezone arithmetic is involved.
    ///
    /// Two bounded queries, because the rule relates each visit to the patient's later ones and that is not a predicate
    /// on a single row.
    /// </remarks>
    [HttpGet("~/api/v1/dashboard/visits/due-back")]
    [RequireFeature(FeatureKeys.FollowUpVisits)]
    // The same gate as the open-visits card: reception and the clinic admin, not a plain doctor, whose own day is the agenda.
    [Authorize(Policy = ClinicAdminOrStaffPolicy.Name)]
    [ProducesResponseType(typeof(List<DueBackVisitDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    public async Task<List<DueBackVisitDto>> DueBack(CancellationToken ct)
    {
        // The clinic's own timezone, not the deployment default: a clinic that is not on the default would otherwise
        // get its window and its "days from today" from another country's calendar.
        var clinic = await scope.RequireClinicAsync(ct);
        var zone = ClinicTime.FindZone(clinic.Timezone);
        var today = ClinicTime.LocalDate(clock.GetUtcNow().UtcDateTime, zone);
        var windowStart = today.AddDays(-30);
        var windowEnd = today.AddDays(30);
        var rows = await scope.Appointments().AsNoTracking()
            .Where(a => a.FollowUpOn != null && a.FollowUpOn >= windowStart && a.FollowUpOn <= windowEnd)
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
                ClosingVisitStart = a.Slot!.StartsAt,
                a.ServiceId,
                ServiceNameAr = a.Service == null ? null : a.Service.NameAr,
                ServiceNameEn = a.Service == null ? null : a.Service.NameEn,
                a.FamilyMemberId,
                FamilyName = a.FamilyMember == null ? null : a.FamilyMember.FullName,
                FamilyRelation = a.FamilyMember == null ? (FamilyRelation?)null : a.FamilyMember.Relation,
            })
            .ToListAsync(ct);
        if (rows.Count == 0) return [];

        // Every later visit of these patients at this clinic, so "booked again" is one comparison per row and never a
        // second request per patient.
        var patientIds = rows.Select(r => r.PatientUserId).Distinct().ToList();
        var earliestClosing = rows.Min(r => r.ClosingVisitStart);
        var later = await scope.Appointments().AsNoTracking()
            .Where(b => patientIds.Contains(b.PatientUserId))
            .Where(b => b.Status != AppointmentStatus.Cancelled && b.Slot!.StartsAt > earliestClosing)
            .Select(b => new { b.Id, b.PatientUserId, b.FamilyMemberId, b.Slot!.StartsAt })
            .ToListAsync(ct);

        // F1: the desk sees the number only if the clinic gave it patients.phone.
        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        return rows
            .Where(r => !later.Any(b => b.Id != r.Id
                && b.PatientUserId == r.PatientUserId
                && b.FamilyMemberId == r.FamilyMemberId
                && b.StartsAt > r.ClosingVisitStart))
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

    /// <summary>
    /// Mark a no-show: an appointment that is Confirmed or CheckedIn, with the desk's reason when it sends one (picklist
    /// code plus free text). A visit that was already started is Completed, not a no-show, so this route never moves an
    /// InProgress one.
    /// </summary>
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
