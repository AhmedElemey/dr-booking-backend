using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Records;

namespace Moonlight.Api.Features.Finance;

/// <summary>
/// What the clinic spent and what left it. Clinic admins only, behind the clinic's own finance switch: reception, a
/// doctor and the person a row is about never read this. Nothing here is deleted; a mistake is voided with a reason.
/// </summary>
[ApiController]
[Route("api/v1/dashboard/expenses")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.ClinicFinance)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class ExpensesController(ExpenseService expenses) : ControllerBase
{
    /// <summary>
    /// The clinic's expenses, newest first, with a range of the days the money was spent and one category when asked for.
    /// A voided row is still listed, marked as voided. The total is in the <c>X-Total-Count</c> header.
    /// </summary>
    [HttpGet]
    [RequirePermission(PermissionKeys.ExpensesView)]
    [ProducesResponseType(typeof(List<ExpenseDto>), StatusCodes.Status200OK)]
    public async Task<List<ExpenseDto>> List(
        DateOnly? from,
        DateOnly? to,
        Guid? categoryId,
        string? status,
        int? page,
        int? pageSize,
        CancellationToken ct)
    {
        var result = await expenses.ListAsync(from, to, categoryId, status, PageRequest.Create(page, pageSize), ct);
        Response.Headers["X-Total-Count"] = result.TotalCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return result.Items.ToList();
    }

    /// <summary>
    /// Record an expense: what was spent, on which day, in which of the clinic's categories. The salaries category is
    /// refused here because payroll writes that row when a payslip is marked paid.
    /// </summary>
    [HttpPost]
    [RequirePermission(PermissionKeys.ExpensesEdit)]
    [ProducesResponseType(typeof(ExpenseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Create(CreateExpenseDto request, CancellationToken ct)
    {
        var created = await expenses.CreateAsync(request, ct);
        return Created($"/api/v1/dashboard/expenses/{created.Id}", created);
    }

    /// <summary>One expense. An expense of another clinic is not found.</summary>
    [HttpGet("{id:guid}")]
    [RequirePermission(PermissionKeys.ExpensesView)]
    [ProducesResponseType(typeof(ExpenseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<ExpenseDto> Get(Guid id, CancellationToken ct) => expenses.GetAsync(id, ct);

    /// <summary>
    /// Void an expense: it was recorded by mistake, or the money came back. Needs a reason, writes it to the clinic audit,
    /// and takes the row out of money out. The automatic salaries row belongs to its payslip: reopen that instead.
    /// </summary>
    [HttpPost("{id:guid}/void")]
    [RequirePermission(PermissionKeys.ExpensesEdit)]
    [ProducesResponseType(typeof(ExpenseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<ExpenseDto> Void(Guid id, VoidExpenseDto request, CancellationToken ct) => expenses.VoidAsync(id, request, ct);

    /// <summary>
    /// Attach the receipt of an expense (multipart field <c>file</c>; pdf, jpg or png, at most 10 MB). A new one replaces
    /// the previous file. The bucket stays private: the file is read back through the route below, with the bearer token.
    /// </summary>
    [HttpPut("{id:guid}/receipt")]
    [RequirePermission(PermissionKeys.ExpensesEdit)]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(ExpenseReceiptDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<ExpenseReceiptDto> UploadReceipt(Guid id, IFormFile? file, CancellationToken ct) =>
        expenses.UploadReceiptAsync(id, file, ct);

    /// <summary>Read the receipt back (needs the bearer token). An expense of another clinic, or one without a receipt, is not found.</summary>
    [HttpGet("{id:guid}/receipt")]
    [RequirePermission(PermissionKeys.ExpensesView)]
    [Produces("application/pdf", "image/jpeg", "image/png")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadReceipt(Guid id, CancellationToken ct) =>
        AttachmentResponse.Create(this, await expenses.OpenReceiptAsync(id, ct));

    /// <summary>The clinic's categories, with the five it starts with created the first time they are read.</summary>
    [HttpGet("categories")]
    [RequirePermission(PermissionKeys.ExpensesView)]
    [ProducesResponseType(typeof(List<ExpenseCategoryDto>), StatusCodes.Status200OK)]
    public Task<List<ExpenseCategoryDto>> Categories(CancellationToken ct) => expenses.CategoriesAsync(ct);

    /// <summary>Add a category of the clinic's own. A name already in use answers 409.</summary>
    [HttpPost("categories")]
    [RequirePermission(PermissionKeys.ExpensesEdit)]
    [ProducesResponseType(typeof(ExpenseCategoryDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateCategory(CreateExpenseCategoryDto request, CancellationToken ct)
    {
        var created = await expenses.CreateCategoryAsync(request, ct);
        return Created($"/api/v1/dashboard/expenses/categories/{created.Id}", created);
    }

    /// <summary>
    /// Money out over a range, defaulting to this month: advances on the day they were handed over, the net of payslips
    /// on the day they were marked paid, and expenses on the day they were spent without the automatic salaries rows, so
    /// nothing is counted twice. A total for each type, a total per category, and a line for every month in the range.
    /// </summary>
    [HttpGet("money-out")]
    [RequirePermission(PermissionKeys.ExpensesView)]
    [ProducesResponseType(typeof(MoneyOutDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public Task<MoneyOutDto> MoneyOut(DateOnly? from, DateOnly? to, CancellationToken ct) =>
        expenses.MoneyOutAsync(from, to, ct);
}
