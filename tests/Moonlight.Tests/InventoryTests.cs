using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 7 of the clinic plan, first unit: the shelf itself, its low-stock threshold, and the movements that change it.
public class InventoryTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Items = "/api/v1/dashboard/inventory/items";

    private Task<Resp> AddAsync(string name = "Composite", decimal quantity = 10, decimal min = 2) =>
        Staff.PostAsync(Items, new { name, unit = "box", quantity, minQuantity = min });

    [Fact]
    public async Task The_switch_is_off_by_default()
    {
        var response = await AddAsync();

        Assert.Equal(403, response.StatusCode);
        Assert.Equal("FEATURE_DISABLED", response.Code);
    }

    [Fact]
    public async Task An_item_starts_with_what_is_on_the_shelf_and_a_matching_first_movement()
    {
        Enable(FeatureKeys.Inventory);

        var created = await AddAsync(quantity: 7);

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(7m, created["quantity"].GetDecimal());
        Assert.Equal("box", created["unit"].GetString());
        var trail = await Staff.GetAsync($"{Items}/{created.Id}/movements");
        var first = Assert.Single(trail.Body.EnumerateArray());
        Assert.Equal("In", first.GetProperty("kind").GetString());
        Assert.Equal(7m, first.GetProperty("balanceAfter").GetDecimal());
    }

    [Fact]
    public async Task Taking_out_more_than_is_there_is_refused()
    {
        Enable(FeatureKeys.Inventory);
        var id = (await AddAsync(quantity: 3)).Id;

        var tooMuch = await Staff.PostAsync($"{Items}/{id}/movements", new { kind = "Out", quantity = 5 });

        Assert.Equal(409, tooMuch.StatusCode);
        var items = await Staff.GetAsync(Items);
        Assert.Equal(3m, Assert.Single(items.Body.EnumerateArray()).GetProperty("quantity").GetDecimal());
    }

    [Fact]
    public async Task Using_and_counting_move_the_shelf_and_keep_the_trail()
    {
        Enable(FeatureKeys.Inventory);
        var id = (await AddAsync(quantity: 10)).Id;

        Assert.Equal(200, (await Staff.PostAsync($"{Items}/{id}/movements", new { kind = "Out", quantity = 4 })).StatusCode);
        var counted = await Staff.PostAsync($"{Items}/{id}/movements", new { kind = "Adjustment", quantity = 5 });

        Assert.Equal(200, counted.StatusCode);
        Assert.Equal(5m, counted["quantity"].GetDecimal());
        var trail = await Staff.GetAsync($"{Items}/{id}/movements");
        Assert.Equal(3, trail.Body.GetArrayLength());
    }

    [Fact]
    public async Task The_low_list_keeps_only_what_is_at_or_below_its_threshold()
    {
        Enable(FeatureKeys.Inventory);
        await AddAsync("Composite", 10, 2);
        var low = await AddAsync("Etchant", 1, 2);

        var list = await Staff.GetAsync($"{Items}?lowOnly=true");

        var row = Assert.Single(list.Body.EnumerateArray());
        Assert.Equal(low.Id, row.GetProperty("id").GetGuid());
        Assert.True(row.GetProperty("isLow").GetBoolean());
    }

    [Fact]
    public async Task A_purchase_brings_the_stock_in_and_writes_the_expense_once()
    {
        Enable(FeatureKeys.Inventory, FeatureKeys.ClinicFinance);
        var id = (await AddAsync("Composite", 2, 1)).Id;

        var bought = await ClinicAdmin.PostAsync($"{Items}/{id}/purchase", new { quantity = 10, totalCostEgp = 450.5m, supplier = "El Nour supplies" });

        Assert.Equal(200, bought.StatusCode);
        Assert.Equal(12m, bought["quantity"].GetDecimal());

        // The purchase seeds the five categories a clinic starts with before it writes its own row into them.
        var categories = await World.WithDbAsync(d => d.ClinicExpenseCategories.AsNoTracking()
            .Where(c => c.ClinicId == Clinic.Id).ToListAsync());
        Assert.Equal(5, categories.Count);

        // The class shares one database, so the row is this item's: the movement carries the expense and nothing else can.
        var movementId = await World.WithDbAsync(d => d.InventoryMovements.AsNoTracking()
            .Where(m => m.ItemId == id && m.Kind == InventoryMovementKind.In)
            .Select(m => m.Id)
            .FirstAsync());
        var expense = await World.WithDbAsync(d => d.ClinicExpenses.AsNoTracking().FirstAsync(x => x.InventoryMovementId == movementId));
        Assert.Equal(450.5m, expense.AmountEgp);
        Assert.Equal(ClinicAdmin.User!.Id, expense.CreatedByUserId);
        var category = Assert.Single(categories, c => c.Id == expense.CategoryId);
        Assert.Equal("خامات", category.Name);
        Assert.False(category.IsSystem);
    }

    [Fact]
    public async Task Reception_cannot_spend_the_clinics_money_on_stock()
    {
        Enable(FeatureKeys.Inventory);
        var id = (await AddAsync("Composite", 2, 1)).Id;

        var response = await Staff.PostAsync($"{Items}/{id}/purchase", new { quantity = 1, totalCostEgp = 10 });

        Assert.Equal(403, response.StatusCode);
        // Nothing moved: the shelf still holds what it did, and no expense was written for this item.
        var stored = await World.WithDbAsync(d => d.InventoryItems.AsNoTracking().FirstAsync(i => i.Id == id));
        Assert.Equal(2m, stored.Quantity);
        // This test class shares one database, so the check is for this item's movements, not the whole expense table.
        Assert.False(await World.WithDbAsync(d => d.ClinicExpenses.AnyAsync(x =>
            x.InventoryMovementId != null
            && d.InventoryMovements.Any(m => m.Id == x.InventoryMovementId && m.ItemId == id))));
    }

    [Fact]
    public async Task Another_clinics_item_is_invisible()
    {
        Enable(FeatureKeys.Inventory);
        var id = (await AddAsync()).Id;
        var other = await World.NewClinicAsync();
        var otherStaff = await World.LoginAsync(await World.NewStaffAsync(other, isAdmin: true));

        var response = await otherStaff.PostAsync($"{Items}/{id}/movements", new { kind = "Out", quantity = 1 });

        Assert.Equal(404, response.StatusCode);
        Assert.Equal(InventoryMovementKind.In, (await World.WithDbAsync(d => d.InventoryMovements.FirstAsync(m => m.ItemId == id))).Kind);
    }
}
