using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A row lock only means something inside a transaction. Outside one it is released the moment the statement ends, so
// two requests both read the same number and both write. These two tests are the ones that fail without the
// transaction: the requests are in flight together, and the loser has to see the winner's write
// (Ahmed, Dec 19, 2026).
public class RowLockConcurrencyTests(PostgresFixture db) : Phase2TestBase(db)
{
    // Four requests in flight at once need a pool of their own, the way the booking races do.
    protected override int? MaxPoolSize => 25;

    private const string Items = "/api/v1/dashboard/inventory/items";

    [Fact]
    public async Task Taking_the_last_box_in_parallel_takes_it_once()
    {
        Enable(FeatureKeys.Inventory);
        var item = await Staff.PostAsync(Items, new { name = "Composite", unit = "box", quantity = 1, minQuantity = 0 });
        Assert.Equal(201, item.StatusCode);

        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => Staff.PostAsync($"{Items}/{item.Id}/movements", new { kind = "Out", quantity = 1 }))));

        // The first request takes the box; the other three wait on the item row, then read a shelf that is empty.
        Assert.Equal(1, results.Count(r => r.StatusCode == 200));
        var refused = results.Where(r => r.StatusCode != 200).ToList();
        Assert.Equal(3, refused.Count);
        Assert.All(refused, r => Assert.Equal(409, r.StatusCode));

        // The screen reads the shelf as a list; there is no single-item route to ask for.
        var shelf = await Staff.GetAsync(Items);
        var row = Assert.Single(shelf.Body.EnumerateArray(), r => r.GetProperty("id").GetGuid() == item.Id);
        Assert.Equal(0m, row.GetProperty("quantity").GetDecimal());
        // The opening count and the one that went out: nothing was taken twice.
        var trail = await Staff.GetAsync($"{Items}/{item.Id}/movements");
        Assert.Equal(2, trail.Body.GetArrayLength());
    }

    [Fact]
    public async Task Paying_the_same_installment_in_parallel_records_only_what_it_owes()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = 1000m });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        // D8: a draft takes no payment, so the plan is started before the parallel payments.
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);

        var installments = $"/api/v1/dashboard/treatment-plans/{plan.Id}/installments";
        var added = await DoctorSession.PostAsync(installments, new { installments = new object[] { new { amountEgp = 1000, dueOn = "2027-02-01" } } });
        Assert.Equal(200, added.StatusCode);
        var installmentId = added["installments"][0].GetProperty("id").GetGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => Staff.PostAsync($"{installments}/{installmentId}/payments", new { amountEgp = 400, method = "Cash" }))));

        // 1000 owed and 400 a time: two go through, and the other two wait on the plan row and then see only 200 left.
        Assert.Equal(2, results.Count(r => r.StatusCode == 200));
        Assert.All(results.Where(r => r.StatusCode != 200), r => Assert.Equal(422, r.StatusCode));

        var money = await DoctorSession.GetAsync(installments);
        Assert.Equal(800m, money["paidEgp"].GetDecimal());
        Assert.Equal(200m, money["remainingEgp"].GetDecimal());
        Assert.Equal(200m, money["installments"][0].GetProperty("remainingEgp").GetDecimal());
        Assert.Equal(2, money["installments"][0].GetProperty("payments").GetArrayLength());
    }
}
