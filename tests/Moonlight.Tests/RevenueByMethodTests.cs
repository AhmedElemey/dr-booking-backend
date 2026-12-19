using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 9 of the clinic plan: the revenue report splits what the clinic collected by the way the money came in, so InstaPay
// and wallet payments are not read as cash.
public class RevenueByMethodTests(PostgresFixture db) : Phase2TestBase(db)
{
    // A completed visit that carries the service's price: a bare booking has no service, so it has nothing to collect.
    private async Task<Guid> PaidVisitAsync(string? method = null, string? transactionRef = null)
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/complete")).StatusCode);
        var paid = method is null
            ? await Staff.PostAsync($"{Dash(booked.Id)}/mark-paid")
            : await Staff.PostAsync($"{Dash(booked.Id)}/mark-paid", new { method, transactionRef });
        Assert.Equal(200, paid.StatusCode);
        return booked.Id;
    }

    // Three visits push the test clock forward by nine hours, which can cross midnight, so the range is a window around
    // today rather than today alone: the point of the test is the split, not the day boundary.
    private static string Window(DateTime now)
    {
        var today = Today(now);
        return $"from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}";
    }

    private async Task<System.Text.Json.JsonElement> TotalsAsync()
    {
        var response = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?{Window(Now)}");
        Assert.Equal(200, response.StatusCode);
        return response["totals"];
    }

    [Fact]
    public async Task InstaPay_and_wallet_money_is_not_counted_as_cash()
    {
        Enable(FeatureKeys.Reports);
        await PaidVisitAsync("InstaPay", "TRX-7");
        await PaidVisitAsync("Wallet");
        await PaidVisitAsync();

        var totals = await TotalsAsync();
        Assert.Equal(900m, totals.GetProperty("collectedEgp").GetDecimal());
        Assert.Equal(300m, totals.GetProperty("cashEgp").GetDecimal());
        Assert.Equal(300m, totals.GetProperty("instapayEgp").GetDecimal());
        Assert.Equal(300m, totals.GetProperty("walletEgp").GetDecimal());
        Assert.Equal(0m, totals.GetProperty("onlineEgp").GetDecimal());
    }

    [Fact]
    public async Task The_csv_carries_one_column_per_way_the_money_came_in()
    {
        Enable(FeatureKeys.Reports);
        await PaidVisitAsync("InstaPay");

        var csv = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?{Window(Now)}&format=csv");

        Assert.Equal(200, csv.StatusCode);
        var text = csv.Body.GetString()!;
        Assert.Contains("onlineEgp,cashEgp,instapayEgp,walletEgp,refundsEgp", text);
        Assert.Contains("total,300.00,300.00,0.00,0.00,300.00,0.00,0.00", text);
    }
}
