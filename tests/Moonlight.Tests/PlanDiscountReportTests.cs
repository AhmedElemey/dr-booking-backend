using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// F8.2 (issue #290): the plan discount reaches the revenue report and its CSV, and every figure agrees with the plan.
public class PlanDiscountReportTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static string Installments(Guid planId) => $"/api/v1/dashboard/treatment-plans/{planId}/installments";

    private static string Discount(Guid planId) => $"/api/v1/dashboard/treatment-plans/{planId}/discount";

    private async Task<(Guid PlanId, Guid[] Installments)> PlanAsync()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments, FeatureKeys.TreatmentPlanDiscount, FeatureKeys.Reports);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = 3000m });
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[] { new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } } },
        });
        Assert.Equal(201, plan.StatusCode);
        await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" });
        var split = await DoctorSession.PostAsync($"{Installments(plan.Id)}/split", new { count = 3, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        return (plan.Id, split["installments"].EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToArray());
    }

    private async Task<(Resp Report, string Csv)> ReportAsync()
    {
        var today = Today(Now).ToString("yyyy-MM-dd");
        var report = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={today}&to={today}");
        Assert.Equal(200, report.StatusCode);
        var csvResponse = await ClinicAdmin.Client.GetAsync($"/api/v1/dashboard/reports/revenue?from={today}&to={today}&format=csv");
        Assert.Equal(System.Net.HttpStatusCode.OK, csvResponse.StatusCode);
        return (report, System.Text.Encoding.UTF8.GetString(await csvResponse.Content.ReadAsByteArrayAsync()));
    }

    [Fact]
    public async Task A_discount_shows_as_a_discount_and_never_as_less_collected_money()
    {
        var (planId, installments) = await PlanAsync();
        var paid = await Staff.PostAsync($"{Installments(planId)}/{installments[0]}/payments", new { amountEgp = 1000, method = "Cash", paidOn = Today(Now).ToString("yyyy-MM-dd") });
        Assert.Equal(200, paid.StatusCode);
        var (before, _) = await ReportAsync();

        // The 15% case on a plan with one installment paid: 450 off.
        var discounted = await ClinicAdmin.PostAsync(Discount(planId), new { percent = 15, reason = "عميل قديم" });
        Assert.Equal(200, discounted.StatusCode);
        var (report, csv) = await ReportAsync();

        // The collected money is exactly what it was: the discount is not negative revenue.
        Assert.Equal(1000m, report["totals"].GetProperty("collectedEgp").GetDecimal());
        Assert.Equal(before["totals"].GetProperty("collectedEgp").GetDecimal(), report["totals"].GetProperty("collectedEgp").GetDecimal());
        Assert.Equal(1000m, report["totals"].GetProperty("planCashEgp").GetDecimal());
        Assert.Equal(before["totals"].GetProperty("discountsEgp").GetDecimal() + 450m, report["totals"].GetProperty("discountsEgp").GetDecimal());
        Assert.Equal(450m, report["totals"].GetProperty("planDiscountsEgp").GetDecimal());
        Assert.Equal(450m, report["series"][0].GetProperty("planDiscountsEgp").GetDecimal());

        // The report, the plan and the installments tell one story: 3000 quoted, 450 off, 2550 owed, 1000 paid, 1550 left.
        var money = await Staff.GetAsync(Installments(planId));
        Assert.Equal(2550m, money["totalEgp"].GetDecimal());
        Assert.Equal(report["totals"].GetProperty("planDiscountsEgp").GetDecimal(), money["discountEgp"].GetDecimal());
        Assert.Equal(report["totals"].GetProperty("collectedEgp").GetDecimal(), money["paidEgp"].GetDecimal());
        Assert.Equal(1550m, money["remainingEgp"].GetDecimal());

        // The CSV carries it: the header names both columns and the total row has both figures.
        var lines = csv.TrimEnd().Split("\r\n");
        Assert.EndsWith(",discountsEgp,planDiscountsEgp", lines[0]);
        var total = lines.Single(l => l.StartsWith("total,", StringComparison.Ordinal)).Split(',');
        Assert.Equal("450.00", total[^1]);
        Assert.Equal(report["totals"].GetProperty("discountsEgp").GetDecimal().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), total[^2]);
        var day = lines[1].Split(',');
        Assert.Equal("450.00", day[^1]);
        Assert.Equal(string.Empty, day[^2]);
    }

    [Fact]
    public async Task A_cleared_discount_leaves_the_report()
    {
        var (planId, _) = await PlanAsync();
        Assert.Equal(200, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10, reason = "عميل قديم" })).StatusCode);
        Assert.Equal(300m, (await ReportAsync()).Report["totals"].GetProperty("planDiscountsEgp").GetDecimal());

        Assert.Equal(200, (await ClinicAdmin.DeleteAsync(Discount(planId))).StatusCode);
        var (report, csv) = await ReportAsync();
        Assert.Equal(0m, report["totals"].GetProperty("planDiscountsEgp").GetDecimal());
        Assert.Contains("0.00", csv.Split("\r\n").Single(l => l.StartsWith("total,", StringComparison.Ordinal)).Split(',')[^1]);
    }
}
