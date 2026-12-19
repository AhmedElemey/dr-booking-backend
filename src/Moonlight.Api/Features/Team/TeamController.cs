using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Api.Features.Team;

/// <summary>
/// The people on the clinic's team: who can sign in to it. A member is not a staff record - the staff record carries the
/// salary, the advances and the attendance and stays when the membership goes - so removing one is its own route.
/// </summary>
[ApiController]
[Route("api/v1/dashboard/team")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.TeamManagement)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class TeamController(StaffService staff) : ControllerBase
{
    /// <summary>
    /// Take one person off the clinic. Clinic admin only. The staff record and its money stay, the login ends, and a
    /// doctor who still has patients booked is refused with the count until those appointments are cancelled or moved.
    /// </summary>
    [HttpDelete("{userId:guid}")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Remove(Guid userId, CancellationToken ct)
    {
        await staff.RemoveMembershipAsync(userId, ct);
        return NoContent();
    }
}
