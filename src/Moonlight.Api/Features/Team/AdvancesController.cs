using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Api.Features.Team;

/// <summary>
/// The clinic's advances: money handed to someone on the team before it was earned, and what is left of it. Clinic
/// admins only, behind the same switch as the staff records. Nothing here writes an expense: an advance is a cash
/// movement, and the person it was given to cannot read this.
/// </summary>
[ApiController]
[Route("api/v1/dashboard/advances")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.TeamManagement)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class AdvancesController(AdvanceService advances) : ControllerBase
{
    /// <summary>
    /// The clinic's advances, newest first. One person when <paramref name="staffMemberId"/> is given, and a range of
    /// the days the money was handed over with <paramref name="from"/> and <paramref name="to"/>. The total is in the
    /// <c>X-Total-Count</c> header.
    /// </summary>
    [HttpGet]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(List<AdvanceDto>), StatusCodes.Status200OK)]
    public async Task<List<AdvanceDto>> List(
        Guid? staffMemberId,
        string? status,
        DateOnly? from,
        DateOnly? to,
        int? page,
        int? pageSize,
        CancellationToken ct)
    {
        var result = await advances.ListAsync(staffMemberId, status, from, to, PageRequest.Create(page, pageSize), ct);
        Response.Headers["X-Total-Count"] = result.TotalCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return result.Items.ToList();
    }

    /// <summary>Hand someone an advance. The day it was given is when it counts as money out.</summary>
    [HttpPost]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(AdvanceDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Create(CreateAdvanceDto request, CancellationToken ct)
    {
        var created = await advances.CreateAsync(request, ct);
        return Created($"/api/v1/dashboard/advances/{created.Id}", created);
    }

    /// <summary>What is left of each person's advances. Cancelled and fully paid ones do not appear.</summary>
    [HttpGet("balances")]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(List<AdvanceBalanceDto>), StatusCodes.Status200OK)]
    public Task<List<AdvanceBalanceDto>> Balances(CancellationToken ct) => advances.BalancesAsync(ct);

    /// <summary>One advance, with what is left of it. An advance of another clinic is not found.</summary>
    [HttpGet("{id:guid}")]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(AdvanceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<AdvanceDto> Get(Guid id, CancellationToken ct) => advances.GetAsync(id, ct);

    /// <summary>
    /// Cancel an advance: the money came back, or it was written off. Needs a reason, writes it to the clinic audit, and
    /// takes the advance out of money out. An advance that instalments have already been taken off cannot be cancelled.
    /// </summary>
    [HttpPost("{id:guid}/cancel")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(AdvanceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<AdvanceDto> Cancel(Guid id, CancelAdvanceDto request, CancellationToken ct) =>
        advances.CancelAsync(id, request, ct);
}
