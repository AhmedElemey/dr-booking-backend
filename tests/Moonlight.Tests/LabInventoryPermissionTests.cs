using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Tests;

// Ahmed, Dec 19, 2026, after the permissions merge: the lab's work and the shelf go on the clinic's matrix too, and the
// money they write stays with the expenses key. Today's rules are the default, so a clinic that never opens the
// permissions screen keeps what it had: everyone in the clinic sees the lab and the stock, and only the admin records
// what either of them cost.
public class LabInventoryPermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Lab = "/api/v1/dashboard/lab-orders";
    private const string Items = "/api/v1/dashboard/inventory/items";

    private Task<Resp> SetMemberAsync(Guid userId, Dictionary<string, bool?> permissions) =>
        ClinicAdmin.PutAsync($"/api/v1/dashboard/permissions/members/{userId}", new { permissions });

    private async Task<Guid> SeenPatientAsync()
    {
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(3)));
        return patient.User!.Id;
    }

    // The defaults are what the clinic runs on today: reception writes a lab order and opens the stock without the owner
    // touching anything.
    [Fact]
    public async Task The_defaults_leave_the_lab_and_the_stock_where_they_were()
    {
        Enable(FeatureKeys.LabOrders, FeatureKeys.Inventory, FeatureKeys.CustomPermissions);
        var patientUserId = await SeenPatientAsync();

        var order = await Staff.PostAsync(Lab, new { patientUserId, workType = "Crown", costEgp = 900m });
        Assert.Equal(201, order.StatusCode);
        Assert.Equal(200, (await Staff.GetAsync(Lab)).StatusCode);

        var item = await Staff.PostAsync(Items, new { name = "Composite", unit = "box", quantity = 4m, minQuantity = 1m });
        Assert.Equal(201, item.StatusCode);
        Assert.Equal(200, (await Staff.GetAsync(Items)).StatusCode);
    }

    [Fact]
    public async Task The_owner_can_close_the_lab_and_the_stock_for_one_member()
    {
        Enable(FeatureKeys.LabOrders, FeatureKeys.Inventory, FeatureKeys.CustomPermissions);
        var patientUserId = await SeenPatientAsync();
        Assert.Equal(201, (await Staff.PostAsync(Lab, new { patientUserId, workType = "Crown" })).StatusCode);

        Assert.Equal(200, (await SetMemberAsync(Staff.User!.Id, new()
        {
            [PermissionKeys.LabView] = false,
            [PermissionKeys.LabEdit] = false,
            [PermissionKeys.InventoryView] = false,
            [PermissionKeys.InventoryEdit] = false,
        })).StatusCode);

        Assert.Equal(403, (await Staff.GetAsync(Lab)).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync(Lab, new { patientUserId, workType = "Bridge" })).StatusCode);
        Assert.Equal(403, (await Staff.GetAsync(Items)).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync(Items, new { name = "Wax", quantity = 2m })).StatusCode);

        // The admin holds them whatever the matrix says: the floor is today's admin rights.
        Assert.Equal(200, (await ClinicAdmin.GetAsync(Lab)).StatusCode);
        Assert.Equal(200, (await ClinicAdmin.GetAsync(Items)).StatusCode);
    }

    // The money: an order's cost and a purchase both write an expense, so both ask expenses.edit. Reception never held
    // that by default, and the owner can now give it to one person without handing over the team screen.
    [Fact]
    public async Task What_the_lab_and_a_purchase_cost_asks_the_expenses_key()
    {
        Enable(FeatureKeys.LabOrders, FeatureKeys.Inventory, FeatureKeys.CustomPermissions);
        var patientUserId = await SeenPatientAsync();
        var order = await Staff.PostAsync(Lab, new { patientUserId, workType = "Crown", costEgp = 1200m });
        Assert.Equal(201, order.StatusCode);
        var item = await Staff.PostAsync(Items, new { name = "Composite", quantity = 5m });
        Assert.Equal(201, item.StatusCode);

        // Reception by default: no expenses.edit, so the money is refused while the records stay open.
        Assert.Equal(403, (await Staff.PostAsync($"{Lab}/{order.Id}/expense", new { })).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync($"{Items}/{item.Id}/purchase", new { quantity = 1m, totalCostEgp = 300m })).StatusCode);

        Assert.Equal(200, (await SetMemberAsync(Staff.User!.Id, new() { [PermissionKeys.ExpensesEdit] = true })).StatusCode);
        Assert.Equal(201, (await Staff.PostAsync($"{Lab}/{order.Id}/expense", new { })).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Items}/{item.Id}/purchase", new { quantity = 1m, totalCostEgp = 300m })).StatusCode);
    }
}
