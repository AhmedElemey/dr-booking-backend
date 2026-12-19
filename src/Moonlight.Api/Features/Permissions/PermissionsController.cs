using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;

namespace Moonlight.Api.Features.Permissions;

/// <summary>
/// The clinic's permissions screen: what each permission is, what each role gets, and what each member was given on his
/// own. The matrix is the clinic admin's; every member reads his own list so the dashboard can hide what the server will
/// refuse anyway. The customPermissions switch does not gate these calls: it decides whether the rows are read, and the
/// matrix reports it as <c>enabled</c> so the screen knows whether changing them would do anything yet.
/// </summary>
[ApiController]
[Route("api/v1/dashboard/permissions")]
[Authorize(Roles = Roles.Dashboard)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class PermissionsController(PermissionService permissions) : ControllerBase
{
    /// <summary>The caller's own permissions, in the clinic of his token. Any member may ask.</summary>
    [HttpGet("me")]
    [ProducesResponseType(typeof(List<string>), StatusCodes.Status200OK)]
    public async Task<List<string>> Mine(CancellationToken ct) =>
        (await permissions.ForCurrentAsync(ct)).Order(StringComparer.Ordinal).ToList();

    /// <summary>The catalog, the two roles and every member of the clinic with the rows he carries.</summary>
    [HttpGet]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(PermissionMatrixDto), StatusCodes.Status200OK)]
    public Task<PermissionMatrixDto> Matrix(CancellationToken ct) => permissions.MatrixAsync(ct);

    /// <summary>What a role of this clinic gets. A key back on its default drops its row.</summary>
    [HttpPut("roles/{role}")]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(RolePermissionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public Task<RolePermissionDto> SetRole(string role, SetRolePermissionsDto request, CancellationToken ct) =>
        permissions.SetRoleAsync(role, request, ct);

    /// <summary>What one member gets on his own. A null value clears his row and puts him back on his role.</summary>
    [HttpPut("members/{userId:guid}")]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(MemberPermissionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public Task<MemberPermissionDto> SetMember(Guid userId, SetMemberPermissionsDto request, CancellationToken ct) =>
        permissions.SetMemberAsync(userId, request, ct);
}
