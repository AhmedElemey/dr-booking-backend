using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Api.Features.Attendance;

/// <summary>
/// A staff member's own attendance: their days, and clocking in and out. Nothing else of theirs is readable here, and
/// the record is found through the account they signed in with, so one person can never read another's days.
/// </summary>
[ApiController]
[Route("api/v1/me/attendance")]
[Authorize(Roles = Roles.ClinicStaff)]
[RequireFeature(FeatureKeys.TeamManagement)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
public class MyAttendanceController(AttendanceService attendance) : ControllerBase
{
    /// <summary>My own days in the range, with my late minutes and worked hours.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(StaffAttendanceDto), StatusCodes.Status200OK)]
    public Task<StaffAttendanceDto> Mine(DateOnly? from, DateOnly? to, CancellationToken ct) =>
        attendance.MineAsync(from, to, ct);

    /// <summary>Clock in. A second check-in while one is still open answers 409.</summary>
    [HttpPost("check-in")]
    [ProducesResponseType(typeof(AttendanceEntryDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CheckIn(MyCheckInDto request, CancellationToken ct)
    {
        var entry = await attendance.CheckInMineAsync(request.Note, ct);
        return Created($"/api/v1/me/attendance/{entry.Id}", entry);
    }

    /// <summary>Clock out: closes my open entry.</summary>
    [HttpPost("check-out")]
    [ProducesResponseType(typeof(AttendanceEntryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<AttendanceEntryDto> CheckOut(CancellationToken ct) => attendance.CheckOutMineAsync(ct);
}

/// <summary>An optional note with my own check-in.</summary>
public sealed record MyCheckInDto(string? Note);
