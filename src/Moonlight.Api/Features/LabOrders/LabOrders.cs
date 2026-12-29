using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Finance;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.LabOrders;

/// <summary>One order as the desk reads it: the patient's name and the doctor's, not their ids alone.</summary>
public sealed record LabOrderDto(
    Guid Id,
    Guid PatientUserId,
    string PatientName,
    Guid? DoctorId,
    string? DoctorName,
    Guid? AppointmentId,
    int? Tooth,
    string WorkType,
    string? LabName,
    DateOnly? DueOn,
    LabOrderStatus Status,
    decimal? CostEgp,
    string? Note,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record SaveLabOrderDto(
    Guid PatientUserId,
    Guid? FamilyMemberId,
    Guid? DoctorId,
    Guid? AppointmentId,
    int? Tooth,
    string WorkType,
    string? LabName,
    DateOnly? DueOn,
    decimal? CostEgp,
    string? Note);

public sealed record LabOrderStatusDto(LabOrderStatus Status);

/// <summary>The money side of an order: which category it lands in, and the day it counts as spent.</summary>
public sealed record LabOrderExpenseDto(Guid? CategoryId, DateOnly? SpentOn, string? Note);

/// <summary>
/// The work a clinic sends to a dental lab. The desk writes an order down, moves it to the lab, marks it back and fitted,
/// or drops it. A doctor sees the orders of their own patients; the clinic's staff sees all of them.
/// </summary>
public sealed class LabOrderService(
    MoonlightDbContext db,
    DashboardScope scope,
    CurrentUser current,
    PermissionService permissions,
    Language lang,
    ExpenseService expenses,
    TimeProvider clock)
{
    /// <summary>The category an order's cost lands in, the first time one records it.</summary>
    private const string LabsCategory = "معامل";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<List<LabOrderDto>> ListAsync(LabOrderStatus? status, Guid? patientUserId, CancellationToken ct)
    {
        var query = db.LabOrders.AsNoTracking().Include(o => o.Patient).Include(o => o.Doctor).AsQueryable();
        if (scope.IsDoctor && !scope.IsClinicAdmin)
        {
            var doctorId = current.DoctorId ?? throw new ApiException(ErrorCodes.Forbidden);
            query = query.Where(o => o.DoctorId == doctorId || o.CreatedByUserId == current.Id);
        }

        if (status is { } s)
        {
            query = query.Where(o => o.Status == s);
        }

        if (patientUserId is { } patient)
        {
            query = query.Where(o => o.PatientUserId == patient);
        }

        var rows = await query
            .OrderBy(o => o.DueOn == null)
            .ThenBy(o => o.DueOn)
            .ThenByDescending(o => o.CreatedAt)
            .Take(500)
            .ToListAsync(ct);
        return rows.Select(ToDto).ToList();
    }

    public async Task<LabOrderDto> CreateAsync(SaveLabOrderDto request, CancellationToken ct)
    {
        var order = new LabOrder
        {
            ClinicId = scope.ClinicId,
            PatientUserId = request.PatientUserId,
            FamilyMemberId = request.FamilyMemberId,
            AppointmentId = request.AppointmentId,
            Tooth = request.Tooth,
            WorkType = "",
            LabName = request.LabName,
            DueOn = request.DueOn,
            CostEgp = request.CostEgp,
            Note = request.Note,
            CreatedByUserId = current.Id,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        Apply(order, request);
        // The order is for a patient this clinic has seen: the same rule the patient file follows.
        var known = await scope.Appointments().AnyAsync(a => a.PatientUserId == request.PatientUserId, ct);
        if (!known)
        {
            throw ApiException.NotFound();
        }

        // The doctor on the order is a doctor of this clinic: another clinic's doctor is a 404, the answer every scoped
        // route gives a row that is not the caller's, and never an order that carries a stranger's name.
        if (request.DoctorId is { } doctorId && !await db.Doctors.AnyAsync(d => d.Id == doctorId && d.ClinicId == scope.ClinicId, ct))
        {
            throw ApiException.NotFound();
        }

        order.DoctorId = OwnDoctorOrNamed(request.DoctorId);

        db.LabOrders.Add(order);
        await db.SaveChangesAsync(ct);
        return await LoadAsync(order.Id, ct);
    }

    public async Task<LabOrderDto> UpdateAsync(Guid id, SaveLabOrderDto request, CancellationToken ct)
    {
        var order = await FindAsync(id, ct);
        // The same rules as writing one: the doctor the order is moved to has to be a doctor of this clinic, and a doctor
        // moves an order to nobody but himself.
        if (request.DoctorId is { } doctorId && !await db.Doctors.AnyAsync(d => d.Id == doctorId && d.ClinicId == scope.ClinicId, ct))
        {
            throw ApiException.NotFound();
        }

        order.DoctorId = OwnDoctorOrNamed(request.DoctorId);
        order.FamilyMemberId = request.FamilyMemberId;
        order.AppointmentId = request.AppointmentId;
        order.Tooth = request.Tooth;
        order.LabName = request.LabName;
        order.DueOn = request.DueOn;
        order.CostEgp = request.CostEgp;
        order.Note = request.Note;
        Apply(order, request);
        await db.SaveChangesAsync(ct);
        return await LoadAsync(order.Id, ct);
    }

    public async Task<LabOrderDto> SetStatusAsync(Guid id, LabOrderStatus status, CancellationToken ct)
    {
        var order = await FindAsync(id, ct);
        // A cancelled order is finished: bringing it back would rewrite what happened to the work.
        if (order.Status == LabOrderStatus.Cancelled && status != LabOrderStatus.Cancelled)
        {
            throw new ApiException(ErrorCodes.InvalidTransition, "A cancelled lab order stays cancelled.", "طلب المعمل الملغى يبقى ملغى.");
        }

        // Fitted is the end of the order: the work is in the patient's mouth, so nothing moves it again.
        if (order.Status == LabOrderStatus.Fitted && status != LabOrderStatus.Fitted)
        {
            throw new ApiException(ErrorCodes.InvalidTransition, "A fitted lab order stays fitted.", "طلب المعمل الذي تم تركيبه لا تتغير حالته.");
        }

        // The order only moves forward: Draft, Sent, Received, Fitted. A step back would rewrite the work's history.
        if (Rank(status) < Rank(order.Status))
        {
            throw new ApiException(ErrorCodes.InvalidTransition, "A lab order only moves forward.", "لا يمكن إرجاع طلب المعمل إلى حالة سابقة.");
        }

        order.Status = status;
        order.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return await LoadAsync(order.Id, ct);
    }

    // Where a status sits in the order's life. Cancelled is not a step on the way, it is handled on its own above.
    private static int Rank(LabOrderStatus status) => status switch
    {
        LabOrderStatus.Draft => 0,
        LabOrderStatus.Sent => 1,
        LabOrderStatus.Received => 2,
        LabOrderStatus.Fitted => 3,
        _ => int.MaxValue,
    };

    /// <summary>
    /// Put the order's cost in the clinic's books: one expense in the labs category, tied to the order so a retried
    /// request cannot record the money twice. The clinic admin's call, like every other money write.
    /// </summary>
    public async Task<Guid> RecordExpenseAsync(Guid id, LabOrderExpenseDto request, CancellationToken ct)
    {
        // The money of the lab is the expenses key, the one the clinic admin holds by default: the owner can hand it to a
        // member, which he could not before.
        await permissions.RequireAsync(PermissionKeys.ExpensesEdit, ct);
        var order = await FindAsync(id, ct);
        if (order.CostEgp is not { } cost || cost <= 0)
        {
            throw ApiException.Validation("costEgp", "The order has no cost yet, so there is nothing to record.");
        }

        if (await db.ClinicExpenses.AnyAsync(x => x.LabOrderId == order.Id, ct))
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "This order's cost is already in the clinic's expenses.",
                "تكلفة هذا الطلب مسجلة بالفعل في مصاريف العيادة.");
        }

        // The five categories a clinic starts with come first, the way the expenses screen seeds them.
        await expenses.EnsureCategoriesAsync(order.ClinicId, ct);
        var category = request.CategoryId is { } given
            ? await db.ClinicExpenseCategories.FirstOrDefaultAsync(c => c.Id == given && c.ClinicId == order.ClinicId, ct)
              ?? throw ApiException.NotFound()
            : await LabsCategoryAsync(order.ClinicId, ct);

        var zone = ClinicTime.FindZone((await scope.RequireClinicAsync(ct)).Timezone);
        var expense = new ClinicExpense
        {
            ClinicId = order.ClinicId,
            CategoryId = category.Id,
            AmountEgp = cost,
            SpentOn = request.SpentOn ?? ClinicTime.LocalDate(Now, zone),
            Note = string.IsNullOrWhiteSpace(request.Note) ? $"Lab order: {order.WorkType}" : request.Note.Trim(),
            CreatedByUserId = current.Id,
            LabOrderId = order.Id,
            Status = ExpenseStatus.Recorded,
            CreatedAt = Now,
        };
        db.ClinicExpenses.Add(expense);
        await db.SaveChangesAsync(ct);
        return expense.Id;
    }

    // The clinic's labs category, made the first time an order records its cost.
    private async Task<ClinicExpenseCategory> LabsCategoryAsync(Guid clinicId, CancellationToken ct)
    {
        var existing = await db.ClinicExpenseCategories.FirstOrDefaultAsync(c => c.ClinicId == clinicId && c.Name == LabsCategory, ct);
        if (existing is not null)
        {
            return existing;
        }

        var created = new ClinicExpenseCategory
        {
            ClinicId = clinicId,
            Name = LabsCategory,
            IsSystem = false,
            CreatedByUserId = current.Id,
            CreatedAt = Now,
        };
        db.ClinicExpenseCategories.Add(created);
        return created;
    }

    // A non-admin doctor's order is always his own: an empty doctorId becomes his, on create and on update, so an update
    // never clears his name, and another doctor's id is refused by the role (403), never confused with the 404 another
    // clinic's doctor gets from the scope check. The desk and the clinic admin keep naming any doctor of the clinic
    // (the owner's decision, 29 Dec 2026).
    private Guid? OwnDoctorOrNamed(Guid? named)
    {
        if (!scope.IsDoctor || scope.IsClinicAdmin)
        {
            return named;
        }

        var own = current.DoctorId ?? throw new ApiException(ErrorCodes.Forbidden);
        if (named is { } other && other != own)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        return own;
    }

    private async Task<LabOrder> FindAsync(Guid id, CancellationToken ct)
    {
        var query = db.LabOrders.AsQueryable();
        if (scope.IsDoctor && !scope.IsClinicAdmin)
        {
            var doctorId = current.DoctorId ?? throw new ApiException(ErrorCodes.Forbidden);
            query = query.Where(o => o.DoctorId == doctorId || o.CreatedByUserId == current.Id);
        }

        return await query.FirstOrDefaultAsync(o => o.Id == id, ct) ?? throw ApiException.NotFound();
    }

    private async Task<LabOrderDto> LoadAsync(Guid id, CancellationToken ct) =>
        ToDto(await db.LabOrders.AsNoTracking().Include(o => o.Patient).Include(o => o.Doctor).FirstAsync(o => o.Id == id, ct));

    private static void Apply(LabOrder order, SaveLabOrderDto request)
    {
        var errors = new ValidationErrors()
            .RequireText(request.WorkType, "workType", 120)
            .RequireText(request.LabName, "labName", 120, required: false)
            .RequireText(request.Note, "note", 1000, required: false);
        if (request.Tooth is { } tooth && tooth is < 1 or > 99)
        {
            errors.Add("tooth", "A tooth number is between 1 and 99.");
        }

        if (request.CostEgp is { } cost && cost < 0)
        {
            errors.Add("costEgp", "The cost cannot be negative.");
        }

        errors.ThrowIfAny();
        order.WorkType = request.WorkType.Trim();
        order.LabName = string.IsNullOrWhiteSpace(request.LabName) ? null : request.LabName.Trim();
        order.Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        order.UpdatedAt = order.UpdatedAt == default ? order.CreatedAt : order.UpdatedAt;
    }

    private LabOrderDto ToDto(LabOrder o) => new(
        o.Id,
        o.PatientUserId,
        o.Patient?.FullName ?? "",
        o.DoctorId,
        o.Doctor is null ? null : lang.Pick(o.Doctor.NameAr, o.Doctor.NameEn),
        o.AppointmentId,
        o.Tooth,
        o.WorkType,
        o.LabName,
        o.DueOn,
        o.Status,
        o.CostEgp,
        o.Note,
        o.CreatedAt,
        o.UpdatedAt);
}

[ApiController]
[Route("api/v1/dashboard/lab-orders")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.LabOrders)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardLabOrdersController(LabOrderService orders) : ControllerBase
{
    /// <summary>Lab orders of the caller's scope, soonest due first (an order with no due date last).</summary>
    [HttpGet]
    [RequirePermission(PermissionKeys.LabView)]
    [ProducesResponseType(typeof(List<LabOrderDto>), StatusCodes.Status200OK)]
    public Task<List<LabOrderDto>> List(LabOrderStatus? status, Guid? patientUserId, CancellationToken ct) =>
        orders.ListAsync(status, patientUserId, ct);

    /// <summary>Write a lab order down for a patient the clinic has seen.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(LabOrderDto), StatusCodes.Status201Created)]
    [RequirePermission(PermissionKeys.LabEdit)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Create(SaveLabOrderDto request, CancellationToken ct)
    {
        var created = await orders.CreateAsync(request, ct);
        return Created($"/api/v1/dashboard/lab-orders/{created.Id}", created);
    }

    /// <summary>Change what the order says: the work, the lab, the tooth, the due date, the cost.</summary>
    [HttpPut("{id:guid}")]
    [RequirePermission(PermissionKeys.LabEdit)]
    [ProducesResponseType(typeof(LabOrderDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<LabOrderDto> Update(Guid id, SaveLabOrderDto request, CancellationToken ct) => orders.UpdateAsync(id, request, ct);

    /// <summary>
    /// Record the order's cost as one expense, in the labs category unless another is named. Clinic admin only; a second
    /// call for the same order is refused, so the money is counted once.
    /// </summary>
    [HttpPost("{id:guid}/expense")]
    [RequirePermission(PermissionKeys.ExpensesEdit)]
    [ProducesResponseType(typeof(Guid), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RecordExpense(Guid id, LabOrderExpenseDto request, CancellationToken ct)
    {
        var expenseId = await orders.RecordExpenseAsync(id, request, ct);
        return Created($"/api/v1/dashboard/expenses/{expenseId}", expenseId);
    }

    /// <summary>Move the order along: sent, received, fitted or cancelled. A cancelled order stays cancelled.</summary>
    [HttpPost("{id:guid}/status")]
    [RequirePermission(PermissionKeys.LabEdit)]
    [ProducesResponseType(typeof(LabOrderDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<LabOrderDto> SetStatus(Guid id, LabOrderStatusDto request, CancellationToken ct) =>
        orders.SetStatusAsync(id, request.Status, ct);
}
