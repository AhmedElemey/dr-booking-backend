using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;

namespace Moonlight.Api.Features.Admin;

[ApiController]
[Route("api/v1/admin")]
// The platform admin surface answers to the console's own scheme and nothing else. A clinic token is not a credential
// here at all: the console signs in with an email and a password, then the authenticator, and no ordinary sign-in hands
// out the platform admin role. One scheme, one door.
[Authorize(AuthenticationSchemes = ConsoleOptions.Scheme, Roles = Roles.PlatformAdmin)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class AdminController(AdminService admin) : ControllerBase
{
    /// <summary>List all clinics, paged.</summary>
    [HttpGet("clinics")]
    [ProducesResponseType(typeof(PagedResult<ClinicDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public Task<PagedResult<ClinicDto>> ListClinics(int? page, int? pageSize, string? q, bool? isActive, CancellationToken ct) =>
        admin.ListClinicsAsync(PageRequest.Create(page, pageSize), q, isActive, ct);

    /// <summary>Every member of one clinic, paged: role, name, phone, whether the account is active, and whether they administer the clinic. <c>q</c> matches a name or a phone.</summary>
    [HttpGet("clinics/{id:guid}/users")]
    [ProducesResponseType(typeof(PagedResult<AdminClinicMemberDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PagedResult<AdminClinicMemberDto>> ListClinicMembers(Guid id, int? page, int? pageSize, string? q, CancellationToken ct) =>
        admin.ListMembersAsync(id, PageRequest.Create(page, pageSize), q, ct);

    /// <summary>Effective feature flags of one clinic: deployment defaults plus the super admin's overrides, and its deposit amount.</summary>
    [HttpGet("clinics/{id:guid}/features")]
    [ProducesResponseType(typeof(AdminClinicFeaturesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<AdminClinicFeaturesDto> GetFeatures(Guid id, CancellationToken ct) =>
        admin.GetFeaturesAsync(id, ct);

    /// <summary>Set or clear per-clinic feature overrides (a null flag value clears the override) and the clinic's fixed deposit amount.</summary>
    [HttpPut("clinics/{id:guid}/features")]
    [ProducesResponseType(typeof(AdminClinicFeaturesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<AdminClinicFeaturesDto> UpdateFeatures(Guid id, UpdateClinicFeaturesDto request, CancellationToken ct) =>
        admin.UpdateFeaturesAsync(id, request, ct);

    /// <summary>Create a clinic. The timezone defaults to Africa/Cairo.</summary>
    [HttpPost("clinics")]
    [ProducesResponseType(typeof(ClinicDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateClinic(CreateClinicDto request, CancellationToken ct)
    {
        var created = await admin.CreateClinicAsync(request, ct);
        return Created($"/api/v1/admin/clinics/{created.Id}", created);
    }

    /// <summary>Hide or show a clinic (and its doctors) everywhere.</summary>
    [HttpPatch("clinics/{id:guid}/active")]
    [ProducesResponseType(typeof(ClinicDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<ClinicDto> SetClinicActive(Guid id, SetActiveDto request, CancellationToken ct) =>
        admin.SetClinicActiveAsync(id, request.IsActive, ct);

    /// <summary>Add a Doctor (also creates the unpublished doctor profile) or ClinicStaff account to a clinic. A phone that already belongs to a doctor or a staff member joins this clinic as a new membership; PHONE_IN_USE when it belongs to a patient or to the other kind of account, MEMBERSHIP_EXISTS when they are already on this clinic's team.</summary>
    [HttpPost("clinics/{id:guid}/users")]
    [ProducesResponseType(typeof(AdminUserDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateUser(Guid id, CreateUserDto request, CancellationToken ct)
    {
        var created = await admin.CreateUserAsync(id, request, ct);
        return Created($"/api/v1/admin/users/{created.Id}", created);
    }

    /// <summary>Deactivate or reactivate a user. Deactivation revokes the user's refresh tokens.</summary>
    [HttpPatch("users/{id:guid}/active")]
    [ProducesResponseType(typeof(AdminUserDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<AdminUserDto> SetUserActive(Guid id, SetActiveDto request, CancellationToken ct) =>
        admin.SetUserActiveAsync(id, request.IsActive, ct);

    /// <summary>Remove a person's membership of one clinic. The sessions that answered for that clinic end with it.</summary>
    [HttpDelete("users/{id:guid}/clinics/{clinicId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveMembership(Guid id, Guid clinicId, CancellationToken ct)
    {
        await admin.RemoveMembershipAsync(id, clinicId, ct);
        return NoContent();
    }

    /// <summary>Grant or revoke the clinic-admin flag on a membership. <c>clinicId</c> names the clinic when the person belongs to more than one.</summary>
    [HttpPatch("users/{id:guid}/admin")]
    [ProducesResponseType(typeof(AdminUserDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<AdminUserDto> SetStaffAdmin(Guid id, SetAdminDto request, CancellationToken ct) =>
        admin.SetStaffAdminAsync(id, request.IsAdmin, request.ClinicId, ct);
}
