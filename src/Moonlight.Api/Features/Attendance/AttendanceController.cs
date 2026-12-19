using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Api.Features.Attendance;

/// <summary>
/// The clinic's attendance: the lateness and absence report, the schedule behind it, and clocking someone in or out on
/// their behalf. Clinic admins only, behind the same feature switch as the staff records it belongs to.
/// </summary>
[ApiController]
[Route("api/v1/dashboard/attendance")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.TeamManagement)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class AttendanceController(AttendanceService attendance) : ControllerBase
{
    /// <summary>
    /// Every person still on the team for the days in the range, with their late minutes, worked minutes and absences.
    /// One person when <paramref name="staffMemberId"/> is given. Absence is counted only for days before today.
    /// </summary>
    [HttpGet]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(List<StaffAttendanceDto>), StatusCodes.Status200OK)]
    public Task<List<StaffAttendanceDto>> Report(DateOnly? from, DateOnly? to, Guid? staffMemberId, CancellationToken ct) =>
        attendance.ReportForClinicAsync(from, to, staffMemberId, ct);

    /// <summary>
    /// Clock someone in. A second check-in while one is still open answers 409, and so does a correction whose instant
    /// falls inside an entry already recorded. With <c>at</c>, which carries its offset, and <c>reason</c> this is a
    /// correction for a day that was not recorded when it happened, and it is written to the clinic audit.
    /// </summary>
    [HttpPost("check-in")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(AttendanceEntryDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CheckIn(StaffCheckDto request, CancellationToken ct)
    {
        var entry = await attendance.CheckInForAsync(request.StaffMemberId, request.Note, request.At, request.Reason, ct);
        return Created($"/api/v1/dashboard/attendance/{entry.Id}", entry);
    }

    /// <summary>
    /// Clock someone out: closes the entry that is open. Nothing open answers 409. This still works for somebody who has
    /// left, so their last entry does not stay open. With <c>at</c>, which carries its offset, and <c>reason</c> this is a
    /// correction, and it is written to the clinic audit.
    /// </summary>
    [HttpPost("check-out")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(AttendanceEntryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<AttendanceEntryDto> CheckOut(StaffCheckDto request, CancellationToken ct) =>
        attendance.CheckOutForAsync(request.StaffMemberId, request.At, request.Reason, ct);

    /// <summary>The schedule in force today for this person.</summary>
    [HttpGet("schedule/{staffMemberId:guid}")]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(WorkScheduleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<WorkScheduleDto> GetSchedule(Guid staffMemberId, CancellationToken ct) =>
        attendance.GetScheduleAsync(staffMemberId, ct);

    /// <summary>Set the fixed schedule from a date, with the lateness grace and the working days.</summary>
    [HttpPut("schedule/{staffMemberId:guid}")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(WorkScheduleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public Task<WorkScheduleDto> SetSchedule(Guid staffMemberId, SetWorkScheduleDto request, CancellationToken ct) =>
        attendance.SetScheduleAsync(staffMemberId, request, ct);
}
