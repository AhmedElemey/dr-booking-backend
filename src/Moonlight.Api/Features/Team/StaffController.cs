using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Api.Features.Team;

/// <summary>
/// The clinic's staff records. Clinic admins only: the role gate keeps patients and doctors out, and every handler asks for
/// a clinic admin before it does anything, so a reception user gets 403 and a platform admin has no way in at all.
/// </summary>
[ApiController]
[Route("api/v1/dashboard/staff")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.TeamManagement)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class StaffController(StaffService staff) : ControllerBase
{
    /// <summary>The clinic's staff, active and left. The total is in the <c>X-Total-Count</c> header.</summary>
    [HttpGet]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(List<StaffDto>), StatusCodes.Status200OK)]
    public async Task<List<StaffDto>> List(string? status, string? q, int? page, int? pageSize, CancellationToken ct)
    {
        var result = await staff.ListAsync(status, q, PageRequest.Create(page, pageSize), ct);
        Response.Headers["X-Total-Count"] = result.TotalCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return result.Items.ToList();
    }

    /// <summary>Add someone to the clinic's team, with or without a login. Writes the first salary row and an audit row.</summary>
    [HttpPost]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(StaffDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create(CreateStaffDto request, CancellationToken ct)
    {
        var created = await staff.CreateAsync(request, ct);
        return Created($"/api/v1/dashboard/staff/{created.Id}", created);
    }

    /// <summary>One staff record, with its salary. A record of another clinic is not found.</summary>
    [HttpGet("{id:guid}")]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(StaffDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<StaffDto> Get(Guid id, CancellationToken ct) => staff.GetAsync(id, ct);

    /// <summary>Change name, job title, phone, notes, hiring date or salary. A salary change adds a history row.</summary>
    [HttpPut("{id:guid}")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(StaffDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<StaffDto> Update(Guid id, UpdateStaffDto request, CancellationToken ct) => staff.UpdateAsync(id, request, ct);

    /// <summary>
    /// Take this person's login off the clinic, from the staff record the team screen already has. Only the membership
    /// goes; the record, its salary and its history stay.
    /// </summary>
    [HttpDelete("{id:guid}/membership")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RemoveMembership(Guid id, CancellationToken ct)
    {
        await staff.RemoveMembershipOfStaffAsync(id, ct);
        return NoContent();
    }

    /// <summary>Work ended on that day. The record and its history stay; the person can still be listed.</summary>
    [HttpPost("{id:guid}/end")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(StaffDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<StaffDto> End(Guid id, EndStaffDto request, CancellationToken ct) => staff.EndAsync(id, request, ct);

    /// <summary>The person came back: the ended date is cleared and the status is Active again.</summary>
    [HttpPost("{id:guid}/reactivate")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(StaffDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<StaffDto> Reactivate(Guid id, CancellationToken ct) => staff.ReactivateAsync(id, ct);

    /// <summary>Point the record at the account this person signs in with. A membership of another clinic is not found.</summary>
    [HttpPut("{id:guid}/link")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(StaffDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<StaffDto> Link(Guid id, LinkStaffDto request, CancellationToken ct) => staff.LinkAsync(id, request, ct);

    /// <summary>Drop the login link. The person stays on the team; the account is untouched.</summary>
    [HttpDelete("{id:guid}/link")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(StaffDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<StaffDto> Unlink(Guid id, CancellationToken ct) => staff.UnlinkAsync(id, ct);

    /// <summary>Memberships of this clinic with no staff record yet: the people who could be linked.</summary>
    /// <summary>Memberships of this clinic with no staff record yet: the people who could be linked.</summary>
    [HttpGet("linkable")]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(List<LinkableMembershipDto>), StatusCodes.Status200OK)]
    public Task<List<LinkableMembershipDto>> Linkable(CancellationToken ct) => staff.LinkableAsync(ct);

    /// <summary>Every salary the record has had, newest first.</summary>
    [HttpGet("{id:guid}/salary-history")]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(List<SalaryHistoryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<List<SalaryHistoryDto>> SalaryHistory(Guid id, CancellationToken ct) => staff.SalaryHistoryAsync(id, ct);

    /// <summary>What was done to this record, newest first.</summary>
    [HttpGet("{id:guid}/audit")]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(List<AuditEntryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<List<AuditEntryDto>> Audit(Guid id, CancellationToken ct) => staff.AuditAsync(id, ct);
}
