using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 10 of the clinic requests, second unit: the plan is paid in installments, and what is paid and what is left is
// read off the rows, never typed in by hand.
public class PlanInstallmentTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Session Patient, Guid UserId, Guid PlanId)> PlanAsync(decimal priceEgp = 3000m, int quantity = 1, int daysAhead = 2)
    {
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(daysAhead)));
        var userId = patient.User!.Id;
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        return (patient, userId, plan.Id);
    }

    private static string Installments(Guid planId) => $"/api/v1/dashboard/treatment-plans/{planId}/installments";

    [Fact]
    public async Task Splitting_a_plan_asks_for_exactly_what_the_plan_costs()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (_, _, planId) = await PlanAsync(priceEgp: 3000m);

        var split = await DoctorSession.PostAsync($"{Installments(planId)}/split", new { count = 3, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        Assert.Equal(3000m, split["totalEgp"].GetDecimal());
        Assert.Equal(3000m, split["scheduledEgp"].GetDecimal());
        Assert.Equal(0m, split["paidEgp"].GetDecimal());
        Assert.Equal(3000m, split["remainingEgp"].GetDecimal());
        var rows = split["installments"].EnumerateArray().ToList();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal(1000m, r.GetProperty("amountEgp").GetDecimal()));
        Assert.Equal("2027-01-10", rows[0].GetProperty("dueOn").GetString());
        Assert.Equal("2027-03-11", rows[2].GetProperty("dueOn").GetString());
        Assert.Equal(1000m, rows[0].GetProperty("remainingEgp").GetDecimal());

        // A plan whose total does not divide evenly gives the odd piaster to the last installment.
        var (_, _, oddPlan) = await PlanAsync(priceEgp: 1000m, quantity: 1, daysAhead: 3);
        var odd = await DoctorSession.PostAsync($"{Installments(oddPlan)}/split", new { count = 3, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, odd.StatusCode);
        Assert.Equal(1000m, odd["scheduledEgp"].GetDecimal());
    }

    [Fact]
    public async Task Money_recorded_against_an_installment_is_paid_and_the_rest_is_left()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (_, userId, planId) = await PlanAsync(priceEgp: 3000m);
        var split = await DoctorSession.PostAsync($"{Installments(planId)}/split", new { count = 3, everyDays = 30, firstDueOn = "2027-01-10" });
        var firstId = split["installments"][0].GetProperty("id").GetGuid();

        var paid = await Staff.PostAsync($"{Installments(planId)}/{firstId}/payments", new { amountEgp = 400, method = "InstaPay", referenceNumber = "TRX-9911" });
        Assert.Equal(200, paid.StatusCode);
        Assert.Equal(400m, paid["paidEgp"].GetDecimal());
        Assert.Equal(2600m, paid["remainingEgp"].GetDecimal());
        var installment = paid["installments"][0];
        Assert.Equal(400m, installment.GetProperty("paidEgp").GetDecimal());
        Assert.Equal(600m, installment.GetProperty("remainingEgp").GetDecimal());
        Assert.Equal("InstaPay", installment.GetProperty("payments")[0].GetProperty("method").GetString());
        Assert.Equal("TRX-9911", installment.GetProperty("payments")[0].GetProperty("referenceNumber").GetString());
        Assert.Equal("Recorded", installment.GetProperty("payments")[0].GetProperty("status").GetString());

        // More than the installment still owes is refused, and nothing is written.
        var tooMuch = await Staff.PostAsync($"{Installments(planId)}/{firstId}/payments", new { amountEgp = 700 });
        Assert.Equal(422, tooMuch.StatusCode);
        Assert.Equal(400m, (await DoctorSession.GetAsync(Installments(planId)))["paidEgp"].GetDecimal());

        // The patient's plan money reads the same way from the payments side.
        var balance = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}/plan-balance");
        Assert.Equal(200, balance.StatusCode);
        var only = Assert.Single(balance.Body.EnumerateArray());
        Assert.Equal(400m, only.GetProperty("paidEgp").GetDecimal());
        Assert.Equal(2600m, only.GetProperty("remainingEgp").GetDecimal());
    }

    // A mistake is cancelled, not deleted: the row stays with its reason, and only the clinic admin may do it.
    [Fact]
    public async Task A_mistaken_payment_is_cancelled_by_the_admin_with_a_reason_and_the_row_stays()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments, FeatureKeys.Reports);
        var (_, _, planId) = await PlanAsync(priceEgp: 1000m);
        var added = await DoctorSession.PostAsync(Installments(planId), new { installments = new object[] { new { amountEgp = 1000, dueOn = "2027-02-01" } } });
        Assert.Equal(200, added.StatusCode);
        var installmentId = added["installments"][0].GetProperty("id").GetGuid();
        var paid = await Staff.PostAsync($"{Installments(planId)}/{installmentId}/payments", new { amountEgp = 1000, method = "Wallet", referenceNumber = "W-77" });
        var paymentId = paid["installments"][0].GetProperty("payments")[0].GetProperty("id").GetGuid();

        var cancel = $"{Installments(planId)}/{installmentId}/payments/{paymentId}/cancel";

        // The desk records the money; only the clinic admin cancels it.
        Assert.Equal(403, (await Staff.PostAsync(cancel, new { reason = "double entry" })).StatusCode);
        Assert.Equal(403, (await DoctorSession.PostAsync(cancel, new { reason = "double entry" })).StatusCode);

        // The reason is part of the record, so it cannot be left out.
        var noReason = await ClinicAdmin.PostAsync(cancel, new { });
        Assert.Equal(400, noReason.StatusCode);
        Assert.Equal("VALIDATION_FAILED", noReason.Code);

        var cancelled = await ClinicAdmin.PostAsync(cancel, new { reason = "double entry" });
        Assert.Equal(200, cancelled.StatusCode);
        Assert.Equal(0m, cancelled["paidEgp"].GetDecimal());
        Assert.Equal(1000m, cancelled["remainingEgp"].GetDecimal());
        var row = cancelled["installments"][0].GetProperty("payments")[0];
        Assert.Equal("Cancelled", row.GetProperty("status").GetString());
        Assert.Equal("double entry", row.GetProperty("cancelReason").GetString());
        Assert.Equal("W-77", row.GetProperty("referenceNumber").GetString());

        // A cancelled payment is money that is not in hand, and the report says so.
        var today = DateOnly.FromDateTime(Now).ToString("yyyy-MM-dd");
        var revenue = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={today}&to={today}");
        Assert.Equal(200, revenue.StatusCode);
        Assert.Equal(0m, revenue["totals"].GetProperty("planWalletEgp").GetDecimal());
    }

    [Fact]
    public async Task Plan_money_reaches_the_revenue_report_split_by_the_way_it_came_in()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments, FeatureKeys.Reports);
        var (_, _, planId) = await PlanAsync(priceEgp: 3000m);
        var split = await DoctorSession.PostAsync($"{Installments(planId)}/split", new { count = 2, everyDays = 30, firstDueOn = DateOnly.FromDateTime(Now).ToString("yyyy-MM-dd") });
        var first = split["installments"][0].GetProperty("id").GetGuid();
        var second = split["installments"][1].GetProperty("id").GetGuid();
        Assert.Equal(200, (await Staff.PostAsync($"{Installments(planId)}/{first}/payments", new { amountEgp = 500, method = "Cash" })).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Installments(planId)}/{second}/payments", new { amountEgp = 300, method = "InstaPay", referenceNumber = "TRX-1" })).StatusCode);

        var today = DateOnly.FromDateTime(Now).ToString("yyyy-MM-dd");
        var revenue = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={today}&to={today}");
        Assert.Equal(200, revenue.StatusCode);
        var totals = revenue["totals"];
        Assert.Equal(500m, totals.GetProperty("planCashEgp").GetDecimal());
        Assert.Equal(300m, totals.GetProperty("planInstaPayEgp").GetDecimal());
        Assert.Equal(0m, totals.GetProperty("planWalletEgp").GetDecimal());
        Assert.Equal(800m, totals.GetProperty("collectedEgp").GetDecimal());
    }

    [Fact]
    public async Task The_schedule_never_asks_for_more_than_the_plan_and_a_paid_installment_cannot_be_deleted()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (_, _, planId) = await PlanAsync(priceEgp: 1000m);

        var over = await DoctorSession.PostAsync(Installments(planId), new { installments = new object[] { new { amountEgp = 1200, dueOn = "2027-02-01" } } });
        Assert.Equal(422, over.StatusCode);
        Assert.Equal(0, (await DoctorSession.GetAsync(Installments(planId)))["installments"].GetArrayLength());

        var ok = await DoctorSession.PostAsync(Installments(planId), new { installments = new object[] { new { amountEgp = 600, dueOn = "2027-02-01" } } });
        Assert.Equal(200, ok.StatusCode);
        var installmentId = ok["installments"][0].GetProperty("id").GetGuid();
        Assert.Equal(200, (await Staff.PostAsync($"{Installments(planId)}/{installmentId}/payments", new { amountEgp = 200 })).StatusCode);

        Assert.Equal(422, (await DoctorSession.DeleteAsync($"{Installments(planId)}/{installmentId}")).StatusCode);
        var second = await DoctorSession.PostAsync(Installments(planId), new { installments = new object[] { new { amountEgp = 400, dueOn = "2027-03-01" } } });
        var emptyId = second["installments"][1].GetProperty("id").GetGuid();
        Assert.Equal(200, (await DoctorSession.DeleteAsync($"{Installments(planId)}/{emptyId}")).StatusCode);
    }

    [Fact]
    public async Task The_switch_keeps_installments_off_and_another_clinic_sees_nothing()
    {
        Enable(FeatureKeys.DentalPlans);
        var (_, _, planId) = await PlanAsync(priceEgp: 1000m);

        var refused = await DoctorSession.GetAsync(Installments(planId));
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
        Assert.Equal("dentalInstallments", refused["feature"].GetString());

        Enable(FeatureKeys.DentalInstallments);
        var stranger = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync("Other")));
        Assert.Equal(404, (await stranger.GetAsync(Installments(planId))).StatusCode);
        // Reception lays out no schedule at all, so it is refused by role before the plan is looked up.
        Assert.Equal(403, (await stranger.PostAsync($"{Installments(planId)}/split", new { count = 2 })).StatusCode);
        var strangerAdmin = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync("Third"), isAdmin: true));
        Assert.Equal(404, (await strangerAdmin.PostAsync($"{Installments(planId)}/split", new { count = 2 })).StatusCode);
    }

    [Fact]
    public async Task A_completed_plan_takes_no_new_schedule()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (_, _, planId) = await PlanAsync(priceEgp: 1000m);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{planId}", new { status = "Active" })).StatusCode);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{planId}", new { status = "Completed" })).StatusCode);

        var refused = await DoctorSession.PostAsync($"{Installments(planId)}/split", new { count = 2 });
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("INVALID_TRANSITION", refused.Code);
    }
}
