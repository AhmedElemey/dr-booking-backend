using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// F8.1 (issue #290): the clinic admin's discount on a treatment plan. A percentage, capped by the clinic (20 until its
// admin changes it) and by the platform (50), with a reason; it comes off the unpaid installments, last one first, and
// paid money never moves. Every figure the clinic reads has to agree to the piaster.
public class PlanDiscountTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Guid UserId, Guid PlanId, Guid ProcedureId, Guid[] Installments)> ThreeInstallmentPlanAsync(decimal priceEgp = 3000m, int daysAhead = 2)
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments, FeatureKeys.TreatmentPlanDiscount, FeatureKeys.Reports);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج " + Guid.NewGuid().ToString("N")[..6], nameEn = "Crown " + Guid.NewGuid().ToString("N")[..6], priceEgp });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(daysAhead)));
        var userId = patient.User!.Id;
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[] { new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } } },
        });
        Assert.Equal(201, plan.StatusCode);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);
        var split = await DoctorSession.PostAsync($"{Installments(plan.Id)}/split", new { count = 3, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var ids = split["installments"].EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToArray();
        return (userId, plan.Id, procedure.Id, ids);
    }

    private static string Installments(Guid planId) => $"/api/v1/dashboard/treatment-plans/{planId}/installments";

    private static string Discount(Guid planId) => $"/api/v1/dashboard/treatment-plans/{planId}/discount";

    private const string CapUrl = "/api/v1/dashboard/settings/plan-discount";

    private async Task PayAsync(Guid planId, Guid installmentId, decimal amount)
    {
        var paid = await Staff.PostAsync($"{Installments(planId)}/{installmentId}/payments", new { amountEgp = amount, method = "Cash" });
        Assert.Equal(200, paid.StatusCode);
    }

    private static List<decimal> Amounts(Resp money) =>
        money["installments"].EnumerateArray().Select(i => i.GetProperty("amountEgp").GetDecimal()).ToList();

    [Fact]
    public async Task The_cap_is_twenty_percent_until_the_admin_changes_it_and_fifty_is_the_platforms_ceiling()
    {
        var (_, planId, _, _) = await ThreeInstallmentPlanAsync();

        var cap = await ClinicAdmin.GetAsync(CapUrl);
        Assert.Equal(200, cap.StatusCode);
        Assert.Equal(20m, cap["maxPercent"].GetDecimal());
        Assert.Equal(50m, cap["platformMaxPercent"].GetDecimal());

        var over = await ClinicAdmin.PostAsync(Discount(planId), new { percent = 25, reason = "عرض الأسبوع" });
        Assert.Equal(400, over.StatusCode);
        Assert.Equal("VALIDATION_FAILED", over.Code);

        // The cap itself cannot be raised above the platform's own limit.
        Assert.Equal(400, (await ClinicAdmin.PutAsync(CapUrl, new { maxPercent = 60 })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PutAsync(CapUrl, new { maxPercent = -1 })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PutAsync(CapUrl, new { })).StatusCode);

        var raised = await ClinicAdmin.PutAsync(CapUrl, new { maxPercent = 50 });
        Assert.Equal(200, raised.StatusCode);
        Assert.Equal(50m, raised["maxPercent"].GetDecimal());

        // Fifty is the ceiling whatever the cap says; sixty never goes through.
        Assert.Equal(400, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 60, reason = "عرض الأسبوع" })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 0, reason = "عرض الأسبوع" })).StatusCode);
        Assert.Equal(200, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 25, reason = "عرض الأسبوع" })).StatusCode);

        // A cap that changes leaves a clinic audit row with both values; a save that changes nothing leaves none.
        await ClinicAdmin.PutAsync(CapUrl, new { maxPercent = 50 });
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking().Where(a => a.ClinicId == Clinic.Id && a.Action == "planDiscountCap.changed").ToListAsync());
        var row = Assert.Single(audit);
        Assert.Contains("20", row.BeforeJson!);
        Assert.Contains("50", row.AfterJson!);
    }

    [Fact]
    public async Task The_reason_is_required_and_at_least_five_characters()
    {
        var (_, planId, _, _) = await ThreeInstallmentPlanAsync();

        Assert.Equal(400, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10 })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10, reason = "   " })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10, reason = "عرض" })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10, reason = new string('x', 501) })).StatusCode);
        Assert.Equal(200, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10, reason = "عرض الأسبوع" })).StatusCode);
    }

    [Fact]
    public async Task Only_the_clinic_admin_can_discount_and_the_switch_must_be_on()
    {
        var (_, planId, _, _) = await ThreeInstallmentPlanAsync();
        var body = new { percent = 10, reason = "عرض الأسبوع" };

        // The control is absent for a doctor and for reception, and the endpoint says so as well.
        Assert.Equal(403, (await DoctorSession.PostAsync(Discount(planId), body)).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync(Discount(planId), body)).StatusCode);
        Assert.Equal(403, (await DoctorSession.DeleteAsync(Discount(planId))).StatusCode);
        Assert.Equal(403, (await Staff.DeleteAsync(Discount(planId))).StatusCode);
        Assert.Equal(403, (await DoctorSession.GetAsync(CapUrl)).StatusCode);
        Assert.Equal(403, (await Staff.PutAsync(CapUrl, new { maxPercent = 30 })).StatusCode);

        // Another clinic's admin cannot see this plan at all.
        var other = await World.NewClinicAsync();
        var otherAdmin = await World.LoginAsync(await World.NewStaffAsync(other, isAdmin: true));
        Assert.Equal(404, (await otherAdmin.PostAsync(Discount(planId), body)).StatusCode);

        Disable(FeatureKeys.TreatmentPlanDiscount);
        var off = await ClinicAdmin.PostAsync(Discount(planId), body);
        Assert.Equal(403, off.StatusCode);
        Assert.Equal("FEATURE_DISABLED", off.Code);
    }

    // The test the owner asked for by name: 3 installments, 1 paid, then 15%. Every figure agrees to the piaster.
    [Fact]
    public async Task Every_figure_agrees_after_a_fifteen_percent_discount_on_a_plan_with_one_installment_paid()
    {
        var (userId, planId, _, installments) = await ThreeInstallmentPlanAsync(3000m);
        await PayAsync(planId, installments[0], 1000m);

        var discounted = await ClinicAdmin.PostAsync(Discount(planId), new { percent = 15, reason = "عميل قديم" });
        Assert.Equal(200, discounted.StatusCode);

        // 15% of 3000 is 450, taken from the last unpaid installment: 1000, 1000, 550.
        Assert.Equal([1000m, 1000m, 550m], Amounts(discounted));
        Assert.Equal(3000m, discounted["grossTotalEgp"].GetDecimal());
        Assert.Equal(450m, discounted["discountEgp"].GetDecimal());
        Assert.Equal(15m, discounted["discountPercent"].GetDecimal());
        Assert.Equal(2550m, discounted["totalEgp"].GetDecimal());
        Assert.Equal(2550m, discounted["scheduledEgp"].GetDecimal());
        Assert.Equal(1000m, discounted["paidEgp"].GetDecimal());
        Assert.Equal(1550m, discounted["remainingEgp"].GetDecimal());
        Assert.Equal(450m, discounted["installments"][2].GetProperty("discountEgp").GetDecimal());

        // The plan screen reads the same total, with the discount beside it.
        var plan = await DoctorSession.GetAsync($"/api/v1/dashboard/treatment-plans/{planId}");
        Assert.Equal(2550m, plan["totalEgp"].GetDecimal());
        Assert.Equal(3000m, plan["grossTotalEgp"].GetDecimal());
        Assert.Equal(450m, plan["discountEgp"].GetDecimal());
        Assert.Equal("عميل قديم", plan["discountReason"].GetString());
        var list = await DoctorSession.GetAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans");
        Assert.Equal(2550m, list.Body[0].GetProperty("totalEgp").GetDecimal());

        // The patient's plan money, read from the payments side.
        var planBalance = Assert.Single((await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}/plan-balance")).Body.EnumerateArray());
        Assert.Equal(2550m, planBalance.GetProperty("totalEgp").GetDecimal());
        Assert.Equal(1550m, planBalance.GetProperty("remainingEgp").GetDecimal());

        // The patient balance: what is owed in total and what is left.
        var balances = await Staff.GetAsync("/api/v1/dashboard/patients/balances?onlyOwing=true");
        var row = balances.Body.EnumerateArray().Single(r => r.GetProperty("userId").GetGuid() == userId);
        Assert.Equal(2550m, row.GetProperty("totalEgp").GetDecimal());
        Assert.Equal(1000m, row.GetProperty("paidEgp").GetDecimal());
        Assert.Equal(1550m, row.GetProperty("remainingEgp").GetDecimal());

        // The payments screen's owed: a desk payment of exactly what is left settles every installment and leaves nothing.
        var settled = await ClinicAdmin.PostAsync($"/api/v1/dashboard/patients/{userId}/payments", new { amountEgp = 1550m, method = "Cash" });
        Assert.Equal(201, settled.StatusCode);
        Assert.Equal(1550m, settled.Body.GetProperty("allocations").EnumerateArray().Sum(a => a.GetProperty("amountEgp").GetDecimal()));
        var after = await Staff.GetAsync($"{Installments(planId)}");
        Assert.Equal(0m, after["remainingEgp"].GetDecimal());
        Assert.Equal(2550m, after["paidEgp"].GetDecimal());
        Assert.All(after["installments"].EnumerateArray(), i => Assert.Equal(0m, i.GetProperty("remainingEgp").GetDecimal()));
    }

    [Fact]
    public async Task Paid_money_never_moves_and_the_discount_walks_back_from_the_last_installment()
    {
        var (_, planId, _, installments) = await ThreeInstallmentPlanAsync(3000m);
        await ClinicAdmin.PutAsync(CapUrl, new { maxPercent = 50 });
        await PayAsync(planId, installments[0], 1000m);
        await PayAsync(planId, installments[2], 600m);

        // 40% of 3000 is 1200: the last installment can give 400 (600 of it is paid), the middle one gives the other 800.
        var discounted = await ClinicAdmin.PostAsync(Discount(planId), new { percent = 40, reason = "حالة خاصة" });
        Assert.Equal(200, discounted.StatusCode);
        Assert.Equal([1000m, 200m, 600m], Amounts(discounted));
        Assert.Equal(1800m, discounted["totalEgp"].GetDecimal());
        Assert.Equal(1800m, discounted["scheduledEgp"].GetDecimal());
        Assert.Equal(1600m, discounted["paidEgp"].GetDecimal());
        Assert.Equal(200m, discounted["remainingEgp"].GetDecimal());
        Assert.Equal(0m, discounted["installments"][0].GetProperty("discountEgp").GetDecimal());

        // More than what is unpaid (3000 minus the 1600 paid is 1400) is refused, and nothing changes.
        var tooMuch = await ClinicAdmin.PostAsync(Discount(planId), new { percent = 50, reason = "حالة خاصة" });
        Assert.Equal(400, tooMuch.StatusCode);
        Assert.Equal("DISCOUNT_EXCEEDS_REMAINING", tooMuch.Code);
        Assert.Equal([1000m, 200m, 600m], Amounts(await Staff.GetAsync(Installments(planId))));
    }

    [Fact]
    public async Task A_new_discount_replaces_the_old_one_and_clearing_gives_back_exactly_what_it_took()
    {
        var (_, planId, _, installments) = await ThreeInstallmentPlanAsync(3000m);
        await PayAsync(planId, installments[0], 1000m);

        Assert.Equal(200, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 20, reason = "الأول" + " ممتاز" })).StatusCode);
        var replaced = await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10, reason = "تعديل الخصم" });
        Assert.Equal(200, replaced.StatusCode);

        // Ten percent, not ten stacked on twenty.
        Assert.Equal([1000m, 1000m, 700m], Amounts(replaced));
        Assert.Equal(300m, replaced["discountEgp"].GetDecimal());
        Assert.Equal(2700m, replaced["totalEgp"].GetDecimal());

        var cleared = await ClinicAdmin.DeleteAsync(Discount(planId));
        Assert.Equal(200, cleared.StatusCode);
        Assert.Equal([1000m, 1000m, 1000m], Amounts(cleared));
        Assert.Equal(3000m, cleared["totalEgp"].GetDecimal());
        Assert.Equal(0m, cleared["discountEgp"].GetDecimal());
        Assert.Equal(2000m, cleared["remainingEgp"].GetDecimal());

        // Clearing a plan that has none changes nothing and writes nothing.
        Assert.Equal(200, (await ClinicAdmin.DeleteAsync(Discount(planId))).StatusCode);

        var plan = await DoctorSession.GetAsync($"/api/v1/dashboard/treatment-plans/{planId}");
        Assert.Equal(0m, plan["discountEgp"].GetDecimal());
        Assert.Equal(JsonValueKindNull, plan.Body.GetProperty("discountReason").ValueKind);

        // Every change is a row with who, what it was, what it became and why.
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.Entity == "treatmentPlan" && a.EntityId == planId && a.Action.StartsWith("discount."))
            .OrderBy(a => a.CreatedAt).ToListAsync());
        Assert.Equal(["discount.applied", "discount.changed", "discount.cleared"], audit.Select(a => a.Action).ToArray());
        Assert.All(audit, a => Assert.Equal(ClinicAdmin.User!.Id, a.ActorUserId));
        Assert.Null(audit[0].BeforeJson);
        Assert.Contains("600", audit[0].AfterJson!);
        Assert.Contains("600", audit[1].BeforeJson!);
        Assert.Contains("300", audit[1].AfterJson!);
        Assert.Equal("تعديل الخصم", audit[1].Reason);
        Assert.Contains("300", audit[2].BeforeJson!);
        Assert.Null(audit[2].AfterJson);
    }

    private const System.Text.Json.JsonValueKind JsonValueKindNull = System.Text.Json.JsonValueKind.Null;

    [Fact]
    public async Task A_plan_with_no_installments_takes_the_discount_off_its_total()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments, FeatureKeys.TreatmentPlanDiscount);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "حشو", nameEn = "Filling", priceEgp = 1000m });
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(3)));
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/treatment-plans", new
        {
            title = "حشو",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = procedure.Id, tooth = 16, quantity = 1 } } } },
        });
        Assert.Equal(201, plan.StatusCode);

        var discounted = await ClinicAdmin.PostAsync(Discount(plan.Id), new { percent = 10, reason = "عميل قديم" });
        Assert.Equal(200, discounted.StatusCode);
        Assert.Equal(900m, discounted["totalEgp"].GetDecimal());
        Assert.Equal(0m, discounted["scheduledEgp"].GetDecimal());

        // What is left to schedule is the net total: splitting it asks for 900, not 1000.
        var split = await DoctorSession.PostAsync($"{Installments(plan.Id)}/split", new { count = 2, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        Assert.Equal([450m, 450m], Amounts(split));
    }

    [Fact]
    public async Task A_cancelled_or_fully_paid_plan_takes_no_discount()
    {
        var (_, planId, _, installments) = await ThreeInstallmentPlanAsync(900m);
        foreach (var installment in installments)
        {
            await PayAsync(planId, installment, 300m);
        }

        var paid = await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10, reason = "عميل قديم" });
        Assert.Equal(409, paid.StatusCode);
        Assert.Equal("PLAN_NOT_DISCOUNTABLE", paid.Code);

        var (_, otherPlan, _, _) = await ThreeInstallmentPlanAsync(900m, daysAhead: 4);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{otherPlan}", new { status = "Cancelled" })).StatusCode);
        var cancelled = await ClinicAdmin.PostAsync(Discount(otherPlan), new { percent = 10, reason = "عميل قديم" });
        Assert.Equal(409, cancelled.StatusCode);
        Assert.Equal("PLAN_NOT_DISCOUNTABLE", cancelled.Code);

        // Clearing is refused on a closed plan too, so the schedule of a cancelled plan is never rewritten.
        var cleared = await ClinicAdmin.DeleteAsync(Discount(otherPlan));
        Assert.Equal(409, cleared.StatusCode);
        Assert.Equal("PLAN_NOT_DISCOUNTABLE", cleared.Code);
    }

    [Fact]
    public async Task The_lines_of_a_discounted_plan_cannot_change_until_the_discount_is_cleared()
    {
        var (_, planId, procedureId, _) = await ThreeInstallmentPlanAsync(3000m);
        Assert.Equal(200, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10, reason = "عميل قديم" })).StatusCode);

        var plan = await DoctorSession.GetAsync($"/api/v1/dashboard/treatment-plans/{planId}");
        var stageId = plan["stages"][0].GetProperty("id").GetGuid();
        var itemId = plan["stages"][0].GetProperty("items")[0].GetProperty("id").GetGuid();

        var add = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{planId}/stages/{stageId}/items", new { procedureId, tooth = 37, quantity = 1 });
        Assert.Equal(409, add.StatusCode);
        Assert.Equal("PLAN_HAS_DISCOUNT", add.Code);
        Assert.Equal(409, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{planId}/stages/{stageId}/items/{itemId}", new { quantity = 2 })).StatusCode);
        Assert.Equal(409, (await DoctorSession.DeleteAsync($"/api/v1/dashboard/treatment-plans/{planId}/stages/{stageId}/items/{itemId}")).StatusCode);
        Assert.Equal(409, (await DoctorSession.DeleteAsync($"/api/v1/dashboard/treatment-plans/{planId}/stages/{stageId}")).StatusCode);

        // The title and the note are not money, so they still change.
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{planId}", new { title = "خطة معدلة" })).StatusCode);

        Assert.Equal(200, (await ClinicAdmin.DeleteAsync(Discount(planId))).StatusCode);
        var added = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{planId}/stages/{stageId}/items", new { procedureId, tooth = 37, quantity = 1 });
        Assert.Equal(200, added.StatusCode);
        Assert.Equal(6000m, added["totalEgp"].GetDecimal());
    }

    // A discount is money the clinic agreed not to ask for, not money it took: the revenue figure moves only with collected money.
    [Fact]
    public async Task A_discount_alone_does_not_change_what_was_collected()
    {
        var (_, planId, _, installments) = await ThreeInstallmentPlanAsync(3000m);
        await PayAsync(planId, installments[0], 500m);
        var today = DateOnly.FromDateTime(Now).ToString("yyyy-MM-dd");
        var before = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={today}&to={today}");

        Assert.Equal(200, (await ClinicAdmin.PostAsync(Discount(planId), new { percent = 10, reason = "عميل قديم" })).StatusCode);
        var after = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={today}&to={today}");
        Assert.Equal(before["totals"].GetProperty("collectedEgp").GetDecimal(), after["totals"].GetProperty("collectedEgp").GetDecimal());
        Assert.Equal(before["totals"].GetProperty("planCashEgp").GetDecimal(), after["totals"].GetProperty("planCashEgp").GetDecimal());
    }
}
