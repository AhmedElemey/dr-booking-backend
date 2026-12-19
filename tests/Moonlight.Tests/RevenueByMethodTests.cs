using System.Text;

using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Reports;

namespace Moonlight.Tests;

// Item 9 of the clinic plan: the revenue report splits what the clinic collected by the way the money came in, so InstaPay
// and wallet payments are not read as cash.
public class RevenueByMethodTests(PostgresFixture db) : Phase2TestBase(db)
{
    // Three completed visits push the test clock nine hours forward, which can cross midnight, so the range is a window
    // around today rather than today alone: the point of the test is the split, not the day boundary.
    private static string Window(DateTime now)
    {
        var today = Today(now);
        return $"from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}";
    }

    // A completed visit that carries the service's price: a bare booking has no service, so it has nothing to collect.
    private async Task PaidVisitAsync(string? method = null, string? transactionRef = null)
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
    }

    // The JSON policy is the app's own, so the test reads the field by name without betting on its casing, and says what
    // the answer did carry when the field is missing.
    private static decimal Money(System.Text.Json.JsonElement totals, string name)
    {
        var hit = totals.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        Assert.True(
            hit.Name is not null,
            $"{name} is not in the revenue totals, which carry: {string.Join(", ", totals.EnumerateObject().Select(p => p.Name))}");
        return hit.Value.GetDecimal();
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
        Assert.Equal(900m, Money(totals, "collectedEgp"));
        Assert.Equal(300m, Money(totals, "cashEgp"));
        Assert.Equal(300m, Money(totals, "instaPayEgp"));
        Assert.Equal(300m, Money(totals, "walletEgp"));
        Assert.Equal(0m, Money(totals, "onlineEgp"));
    }

    [Fact]
    public void The_csv_carries_one_column_per_way_the_money_came_in()
    {
        var report = new RevenueReportDto(
            new RevenueTotalsDto(0m, 300m, 0m, 0m, 0m, 0m, InstaPayEgp: 300m, WalletEgp: 0m),
            [],
            []);

        var csv = Encoding.UTF8.GetString(ReportService.ToCsv(report));

        Assert.Contains("period,expectedEgp,collectedEgp,onlineEgp,cashEgp,instapayEgp,walletEgp,refundsEgp", csv);
        Assert.Contains("total,0.00,300.00,0.00,0.00,300.00,0.00,0.00", csv);
    }
}
