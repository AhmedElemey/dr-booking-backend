using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Api.Features.Team;

/// <summary>
/// The clinic's payroll: one payslip per person per month, recorded and never paid from here. Clinic admins only, behind
/// the same switch as the staff records and the advances. The person themselves has no route here, and a platform admin
/// has no way in.
/// </summary>
[ApiController]
[Route("api/v1/dashboard/payslips")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.TeamManagement)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class PayslipsController(PayslipService payslips) : ControllerBase
{
    /// <summary>
    /// The clinic's payslips, newest month first. One person when <paramref name="staffMemberId"/> is given, and one month
    /// with <paramref name="year"/> and <paramref name="month"/>. The total is in the <c>X-Total-Count</c> header.
    /// </summary>
    [HttpGet]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(List<PayslipDto>), StatusCodes.Status200OK)]
    public async Task<List<PayslipDto>> List(
        Guid? staffMemberId,
        string? status,
        int? year,
        int? month,
        int? page,
        int? pageSize,
        CancellationToken ct)
    {
        var result = await payslips.ListAsync(staffMemberId, status, year, month, PageRequest.Create(page, pageSize), ct);
        Response.Headers["X-Total-Count"] = result.TotalCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return result.Items.ToList();
    }

    /// <summary>Open the month's draft. The base is the salary in force at the end of that month. One payslip per person per month.</summary>
    [HttpPost]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(PayslipDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create(CreatePayslipDto request, CancellationToken ct)
    {
        var created = await payslips.CreateAsync(request, ct);
        return Created($"/api/v1/dashboard/payslips/{created.Id}", created);
    }

    /// <summary>
    /// What the month's attendance says before any deduction is entered: days expected, days absent, minutes late, and the
    /// deduction one day's pay per absent day would mean. A suggestion only.
    /// </summary>
    [HttpGet("suggestion")]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(PayslipSuggestionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PayslipSuggestionDto> Suggest(Guid staffMemberId, int? year, int? month, CancellationToken ct) =>
        payslips.SuggestAsync(staffMemberId, year, month, ct);

    /// <summary>One payslip with its lines and the instalments it took. A payslip of another clinic is not found.</summary>
    [HttpGet("{id:guid}")]

    [RequirePermission(PermissionKeys.TeamView)]
    [ProducesResponseType(typeof(PayslipDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PayslipDto> Get(Guid id, CancellationToken ct) => payslips.GetAsync(id, ct);

    /// <summary>The note on a draft. A finalized payslip is reopened before it can change.</summary>
    [HttpPut("{id:guid}")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(PayslipDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<PayslipDto> Update(Guid id, UpdatePayslipDto request, CancellationToken ct) =>
        payslips.UpdateAsync(id, request, ct);

    /// <summary>A bonus or a deduction on a draft, with the reason. Nothing is added automatically.</summary>
    [HttpPost("{id:guid}/lines")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(PayslipDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AddLine(Guid id, AddPayslipLineDto request, CancellationToken ct)
    {
        var payslip = await payslips.AddLineAsync(id, request, ct);
        return Created($"/api/v1/dashboard/payslips/{id}", payslip);
    }

    /// <summary>Cancel a line on a draft with a reason. The row stays and the month's sums ignore it.</summary>
    [HttpPost("{id:guid}/lines/{lineId:guid}/cancel")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(PayslipDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<PayslipDto> CancelLine(Guid id, Guid lineId, CancelPayslipLineDto request, CancellationToken ct) =>
        payslips.CancelLineAsync(id, lineId, request, ct);

    /// <summary>
    /// Close the month: sum the bonuses and deductions, take the advance instalment off the salary (capped so the net never
    /// goes below zero, the rest stays owed for the next month), and write it to the clinic audit.
    /// </summary>
    [HttpPost("{id:guid}/finalize")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(PayslipDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<PayslipDto> Finalize(Guid id, FinalizePayslipDto? request, CancellationToken ct) =>
        payslips.FinalizeAsync(id, request, ct);

    /// <summary>Record that the money left: the day and the way, cash or transfer. Nothing is paid from here.</summary>
    [HttpPost("{id:guid}/mark-paid")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(PayslipDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<PayslipDto> MarkPaid(Guid id, MarkPayslipPaidDto request, CancellationToken ct) =>
        payslips.MarkPaidAsync(id, request, ct);

    /// <summary>
    /// Undo a finalized month with a reason: the instalments it took stop counting and the advances owe them again, and the
    /// payslip goes back to a draft. The reason goes into the clinic audit.
    /// </summary>
    [HttpPost("{id:guid}/reopen")]

    [RequirePermission(PermissionKeys.TeamEdit)]
    [ProducesResponseType(typeof(PayslipDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<PayslipDto> Reopen(Guid id, ReopenPayslipDto request, CancellationToken ct) =>
        payslips.ReopenAsync(id, request, ct);

    /// <summary>
    /// The printable payslip: one page the dashboard opens and prints, or saves as a PDF from the browser. It is never sent
    /// over WhatsApp or by any other message.
    /// </summary>
    [HttpGet("{id:guid}/print")]

    [RequirePermission(PermissionKeys.TeamView)]
    [Produces("text/html")]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Print(Guid id, CancellationToken ct)
    {
        // The page is served from the API's origin: nothing in it may load, run or frame anything from outside.
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:";
        return Content(await payslips.PrintAsync(id, ct), "text/html; charset=utf-8");
    }
}
