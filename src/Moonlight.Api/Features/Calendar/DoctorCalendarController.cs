using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Api.Features.Calendar;

/// <summary>
/// The doctor's own Google Calendar connection. Three of the four routes need the doctor's own session; the callback
/// does not, because it is the browser coming back from Google, and its signed state is what proves who started it.
/// The switch is asked per action rather than on the class: the callback has no session, so a class-level
/// [RequireFeature] would read the deployment default (off) and refuse a clinic that had opened the switch for itself.
/// </summary>
[ApiController]
[Route("api/v1/dashboard/calendar")]
[Authorize(Roles = Roles.Doctor)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DoctorCalendarController(DoctorCalendarService calendar) : ControllerBase
{
    /// <summary>Whether this doctor's calendar is connected, and why it is not working when it is not.</summary>
    [HttpGet]
    [RequireFeature(FeatureKeys.DoctorCalendarSync)]
    [ProducesResponseType(typeof(DoctorCalendarStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<DoctorCalendarStatusDto> Status(CancellationToken ct) => calendar.StatusAsync(ct);

    /// <summary>
    /// The Google address to send this doctor's browser to. 409 CALENDAR_NOT_CONFIGURED until the owner's OAuth client
    /// is set on the server.
    /// </summary>
    [HttpPost("connect")]
    [RequireFeature(FeatureKeys.DoctorCalendarSync)]
    [ProducesResponseType(typeof(DoctorCalendarConnectDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DoctorCalendarConnectDto> Connect(CancellationToken ct) => calendar.ConnectAsync(ct);

    /// <summary>
    /// Google's way back. Public by necessity and safe by construction: the state is signed and expires, and it names
    /// the doctor it was issued for. When Calendar:DashboardRedirectUrl is set the browser is sent back there with
    /// <c>?calendar=connected</c>, <c>denied</c>, <c>no_refresh_token</c>, <c>missing_code</c> or <c>error</c>.
    /// </summary>
    [HttpGet("callback")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(DoctorCalendarCallbackDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Callback(string? code, string? state, string? error, CancellationToken ct)
    {
        var answer = await calendar.CallbackAsync(code, state, error, ct);
        return calendar.Redirect is { } target ? Redirect(target) : Ok(answer);
    }

    /// <summary>Gives the connection up. The row goes; the events already in his calendar stay.</summary>
    [HttpDelete]
    [RequireFeature(FeatureKeys.DoctorCalendarSync)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Disconnect(CancellationToken ct)
    {
        await calendar.DisconnectAsync(ct);
        return NoContent();
    }
}
