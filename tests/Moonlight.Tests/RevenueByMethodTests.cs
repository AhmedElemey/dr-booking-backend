using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 9 of the clinic plan: the revenue report splits what the clinic collected by the way the money came in, so InstaPay
// and wallet payments are not read as cash.
public class RevenueByMethodTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<System.Text.Json.JsonElement> TotalsAsync()
    {
        var today = Today(Now);
        var response = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, response.StatusCode);
        return response["totals"];
    }

    [Fact]
    public async Task InstaPay_and_wallet_money_is_not_counted_as_cash()
    {
        Enable(FeatureKeys.Reports);
        var (transferId, _, _) = await CompletedVisitAsync();
        var (walletId, _, _) = await CompletedVisitAsync();
        var (cashId, _, _) = await CompletedVisitAsync();

        Assert.Equal(200, (await Staff.PostAsync($"{Dash(transferId)}/mark-paid", new { method = "InstaPay", transactionRef = "TRX-7" })).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(walletId)}/mark-paid", new { method = "Wallet" })).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(cashId)}/mark-paid")).StatusCode);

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
        var (id, _, _) = await CompletedVisitAsync();
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/mark-paid", new { method = "InstaPay" })).StatusCode);

        var today = Today(Now);
        var csv = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}&format=csv");

        Assert.Equal(200, csv.StatusCode);
        var text = csv.Body.GetString()!;
        Assert.Contains("onlineEgp,cashEgp,instapayEgp,walletEgp,refundsEgp", text);
        Assert.Contains("total,300.00,300.00,0.00,0.00,300.00,0.00,0.00", text);
    }
}
