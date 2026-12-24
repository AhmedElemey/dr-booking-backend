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

namespace Moonlight.Api.Features.Inventory;

/// <summary>One item on the shelf, with what the clinic needs to decide whether to buy more.</summary>
public sealed record InventoryItemDto(
    Guid Id,
    string Name,
    string? Unit,
    decimal Quantity,
    decimal MinQuantity,
    bool IsLow,
    bool IsActive,
    DateTime UpdatedAt);

/// <summary>One movement of stock, newest first on the item's trail.</summary>
public sealed record InventoryMovementDto(
    Guid Id,
    InventoryMovementKind Kind,
    decimal Quantity,
    decimal BalanceAfter,
    Guid? AppointmentId,
    string? Note,
    Guid CreatedByUserId,
    DateTime CreatedAt);

public sealed record SaveInventoryItemDto(string Name, string? Unit, decimal MinQuantity, bool? IsActive);

public sealed record NewInventoryItemDto(string Name, string? Unit, decimal Quantity, decimal MinQuantity);

public sealed record NewInventoryMovementDto(InventoryMovementKind Kind, decimal Quantity, Guid? AppointmentId, string? Note);

/// <summary>Stock bought: what came in, what it cost, and who it was bought from.</summary>
public sealed record PurchaseInventoryDto(decimal Quantity, decimal TotalCostEgp, string? Supplier, DateOnly? SpentOn, string? Note);

/// <summary>
/// What the clinic keeps on the shelf. Stock changes only through a movement, so the trail and the number always agree.
/// Receiving stock does not write an expense here: the purchase unit records that once, in the clinic's books.
/// </summary>
public sealed class InventoryService(
    MoonlightDbContext db,
    DashboardScope scope,
    CurrentUser current,
    PermissionService permissions,
    ExpenseService expenses,
    TimeProvider clock)
{
    /// <summary>The category a purchase writes into: one of the five every clinic starts with.</summary>
    private const string MaterialsCategory = "خامات";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<List<InventoryItemDto>> ListItemsAsync(string? search, bool lowOnly, CancellationToken ct)
    {
        var query = db.InventoryItems.AsNoTracking().Where(i => i.IsActive);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(i => EF.Functions.ILike(i.Name, pattern));
        }

        var rows = await query.OrderBy(i => i.Name).Take(500).ToListAsync(ct);
        var items = rows.Select(ToDto).ToList();
        return lowOnly ? items.Where(i => i.IsLow).ToList() : items;
    }

    public async Task<InventoryItemDto> CreateAsync(NewInventoryItemDto request, CancellationToken ct)
    {
        if (request.Quantity < 0)
        {
            throw ApiException.Validation("quantity", "The opening quantity cannot be negative.");
        }

        var name = (request.Name ?? string.Empty).Trim();
        var item = new InventoryItem
        {
            ClinicId = scope.ClinicId,
            Name = name,
            Unit = string.IsNullOrWhiteSpace(request.Unit) ? null : request.Unit.Trim(),
            MinQuantity = request.MinQuantity,
            Quantity = 0,
            CreatedByUserId = current.Id,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        Apply(item, new SaveInventoryItemDto(name, request.Unit, request.MinQuantity, true));
        db.InventoryItems.Add(item);
        if (request.Quantity > 0)
        {
            // The opening count is a movement like any other, so the trail starts where the shelf did.
            db.InventoryMovements.Add(Movement(item, InventoryMovementKind.In, request.Quantity, request.Quantity, null, "Opening count"));
        }

        item.Quantity = request.Quantity;
        await db.SaveChangesAsync(ct);
        return ToDto(item);
    }

    public async Task<InventoryItemDto> UpdateAsync(Guid id, SaveInventoryItemDto request, CancellationToken ct)
    {
        var item = await FindAsync(id, ct);
        Apply(item, request);
        if (request.IsActive is false)
        {
            item.IsActive = false;
        }

        await db.SaveChangesAsync(ct);
        return ToDto(item);
    }

    public async Task<InventoryItemDto> MoveAsync(Guid id, NewInventoryMovementDto request, CancellationToken ct)
    {
        // The quantity on the shelf is read and then written, so one transaction holds the item row from the lock to
        // the commit: two movements at the same moment cannot both pass the "is there enough" check, the second waits
        // and then reads what the first one wrote. A lock outside a transaction is released at once (Ahmed, Dec 19, 2026).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockItemAsync(id, ct);
        var item = await FindAsync(id, ct);
        if (request.Quantity <= 0)
        {
            throw ApiException.Validation("quantity", "A movement is more than zero; the kind says which way it went.");
        }

        if (request.AppointmentId is { } appointmentId && !await scope.Appointments().AnyAsync(a => a.Id == appointmentId, ct))
        {
            throw ApiException.NotFound();
        }

        var balance = request.Kind switch
        {
            InventoryMovementKind.In => item.Quantity + request.Quantity,
            InventoryMovementKind.Out => item.Quantity - request.Quantity,
            // A count says what is really on the shelf, so the number given is the balance, not a difference.
            _ => request.Quantity,
        };
        if (balance < 0)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"There are {item.Quantity} on the shelf, so {request.Quantity} cannot be taken out.",
                $"الكمية المتاحة في المخزون: {item.Quantity}، فلا يمكن صرف {request.Quantity}.");
        }

        var moved = request.Kind == InventoryMovementKind.Adjustment ? Math.Abs(balance - item.Quantity) : request.Quantity;
        item.Quantity = balance;
        item.UpdatedAt = Now;
        db.InventoryMovements.Add(Movement(item, request.Kind, moved, balance, request.AppointmentId, request.Note));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDto(item);
    }

    /// <summary>
    /// A purchase: the stock comes in and the clinic's books get the money, once. The expense lands in the clinic's
    /// materials category, the way payroll writes the salaries row, and it is tied to the movement so the same purchase
    /// can never be recorded twice. The clinic admin's call, like every other money write.
    /// </summary>
    public async Task<InventoryItemDto> PurchaseAsync(Guid id, PurchaseInventoryDto request, CancellationToken ct)
    {
        // A purchase spends the clinic's money, so it asks the expenses key: the admin holds it by default, and the owner
        // can give it to a member without giving away the whole team screen.
        await permissions.RequireAsync(PermissionKeys.ExpensesEdit, ct);
        // The purchase adds to the shelf and writes the expense in one go: both land or neither does, with the item row
        // held until the commit (Ahmed, Dec 19, 2026).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockItemAsync(id, ct);
        if (request.Quantity <= 0)
        {
            throw ApiException.Validation("quantity", "A purchase brings in more than zero.");
        }

        if (request.TotalCostEgp <= 0)
        {
            throw ApiException.Validation("totalCostEgp", "A purchase costs more than zero.");
        }

        var item = await FindAsync(id, ct);

        // The five categories a clinic starts with come first, the way the expenses screen seeds them.
        await expenses.EnsureCategoriesAsync(item.ClinicId, ct);
        var category = await db.ClinicExpenseCategories
            .Where(c => c.ClinicId == item.ClinicId && c.Name == MaterialsCategory)
            .FirstOrDefaultAsync(ct);
        if (category is null)
        {
            category = new ClinicExpenseCategory
            {
                ClinicId = item.ClinicId,
                Name = MaterialsCategory,
                IsSystem = false,
                CreatedByUserId = current.Id,
                CreatedAt = Now,
            };
            db.ClinicExpenseCategories.Add(category);
        }

        var balance = item.Quantity + request.Quantity;
        var movement = Movement(item, InventoryMovementKind.In, request.Quantity, balance, null,
            string.IsNullOrWhiteSpace(request.Supplier) ? request.Note : $"Purchase from {request.Supplier.Trim()}");
        db.InventoryMovements.Add(movement);
        item.Quantity = balance;
        item.UpdatedAt = Now;

        var zone = ClinicTime.FindZone((await scope.RequireClinicAsync(ct)).Timezone);
        db.ClinicExpenses.Add(new ClinicExpense
        {
            ClinicId = item.ClinicId,
            CategoryId = category.Id,
            AmountEgp = request.TotalCostEgp,
            SpentOn = request.SpentOn ?? ClinicTime.LocalDate(Now, zone),
            Note = $"{item.Name} × {request.Quantity:0.###}{(string.IsNullOrWhiteSpace(item.Unit) ? "" : " " + item.Unit)}",
            CreatedByUserId = current.Id,
            InventoryMovementId = movement.Id,
            Status = ExpenseStatus.Recorded,
            CreatedAt = Now,
        });

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDto(item);
    }

    public async Task<List<InventoryMovementDto>> MovementsAsync(Guid id, CancellationToken ct)
    {
        await FindAsync(id, ct);
        return await db.InventoryMovements.AsNoTracking()
            .Where(m => m.ItemId == id)
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Take(100)
            .Select(m => new InventoryMovementDto(m.Id, m.Kind, m.Quantity, m.BalanceAfter, m.AppointmentId, m.Note, m.CreatedByUserId, m.CreatedAt))
            .ToListAsync(ct);
    }

    // The row lock behind every change of quantity: a movement and a purchase take it before reading what is on the shelf.
    private Task LockItemAsync(Guid id, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM inventory_items WHERE id = {id} FOR UPDATE", ct);

    private async Task<InventoryItem> FindAsync(Guid id, CancellationToken ct) =>
        await db.InventoryItems.FirstOrDefaultAsync(i => i.Id == id, ct) ?? throw ApiException.NotFound();

    private InventoryMovement Movement(InventoryItem item, InventoryMovementKind kind, decimal quantity, decimal balance, Guid? appointmentId, string? note) => new()
    {
        ClinicId = item.ClinicId,
        ItemId = item.Id,
        Kind = kind,
        Quantity = quantity,
        BalanceAfter = balance,
        AppointmentId = appointmentId,
        Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
        CreatedByUserId = current.Id,
        CreatedAt = Now,
    };

    private static void Apply(InventoryItem item, SaveInventoryItemDto request)
    {
        new ValidationErrors()
            .RequireText(request.Name, "name", 120)
            .RequireText(request.Unit, "unit", 20, required: false)
            .ThrowIfAny();
        if (request.MinQuantity < 0)
        {
            throw ApiException.Validation("minQuantity", "The low-stock threshold cannot be negative.");
        }

        item.Name = request.Name.Trim();
        item.Unit = string.IsNullOrWhiteSpace(request.Unit) ? null : request.Unit.Trim();
        item.MinQuantity = request.MinQuantity;
        item.UpdatedAt = DateTime.UtcNow;
    }

    private static InventoryItemDto ToDto(InventoryItem i) =>
        new(i.Id, i.Name, i.Unit, i.Quantity, i.MinQuantity, i.MinQuantity > 0 && i.Quantity <= i.MinQuantity, i.IsActive, i.UpdatedAt);
}

[ApiController]
[Route("api/v1/dashboard/inventory")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.Inventory)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardInventoryController(InventoryService inventory) : ControllerBase
{
    /// <summary>The clinic's shelf, by name. <c>lowOnly=true</c> keeps what is at or below its threshold.</summary>
    [HttpGet("items")]
    [RequirePermission(PermissionKeys.InventoryView)]
    [ProducesResponseType(typeof(List<InventoryItemDto>), StatusCodes.Status200OK)]
    public Task<List<InventoryItemDto>> Items(string? search, bool? lowOnly, CancellationToken ct) =>
        inventory.ListItemsAsync(search, lowOnly ?? false, ct);

    /// <summary>Add an item, with what is on the shelf today as its opening count.</summary>
    [HttpPost("items")]
    [RequirePermission(PermissionKeys.InventoryEdit)]
    [ProducesResponseType(typeof(InventoryItemDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create(NewInventoryItemDto request, CancellationToken ct)
    {
        var created = await inventory.CreateAsync(request, ct);
        return Created($"/api/v1/dashboard/inventory/items/{created.Id}", created);
    }

    /// <summary>Rename an item, change its unit or its low-stock threshold, or retire it.</summary>
    [HttpPut("items/{id:guid}")]
    [RequirePermission(PermissionKeys.InventoryEdit)]
    [ProducesResponseType(typeof(InventoryItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<InventoryItemDto> Update(Guid id, SaveInventoryItemDto request, CancellationToken ct) =>
        inventory.UpdateAsync(id, request, ct);

    /// <summary>Receive stock, use it up, or correct the count. Taking out more than is there is refused.</summary>
    [HttpPost("items/{id:guid}/movements")]
    [RequirePermission(PermissionKeys.InventoryEdit)]
    [ProducesResponseType(typeof(InventoryItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<InventoryItemDto> Move(Guid id, NewInventoryMovementDto request, CancellationToken ct) =>
        inventory.MoveAsync(id, request, ct);

    /// <summary>
    /// Buy stock: the quantity comes in and one expense lands in the clinic's materials category, tied to the movement so
    /// it cannot be recorded twice. Clinic admin only, like every other money write.
    /// </summary>
    [HttpPost("items/{id:guid}/purchase")]
    [RequirePermission(PermissionKeys.ExpensesEdit)]
    [ProducesResponseType(typeof(InventoryItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<InventoryItemDto> Purchase(Guid id, PurchaseInventoryDto request, CancellationToken ct) =>
        inventory.PurchaseAsync(id, request, ct);

    /// <summary>The item's trail, newest first.</summary>
    [HttpGet("items/{id:guid}/movements")]
    [RequirePermission(PermissionKeys.InventoryView)]
    [ProducesResponseType(typeof(List<InventoryMovementDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<List<InventoryMovementDto>> Movements(Guid id, CancellationToken ct) => inventory.MovementsAsync(id, ct);
}
