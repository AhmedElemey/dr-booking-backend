using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// D8: a draft treatment plan takes no payment. Money on a draft is counted in the cash close but not in the patient's
// balance (that counts active and completed plans only), so the same pound is in one place and missing from the other.
// Adding, splitting, editing, deleting and cancelling stay open on a draft, and a draft that already holds a payment
// stays usable: the payment is listed, it can be cancelled, and the plan can still be started.
public class DraftPlanPaymentTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private static string Plan(Guid planId) => $"/api/v1/dashboard/treatment-plans/{planId}";

    private static string Installments(Guid planId) => $"{Plan(planId)}/installments";

    /// <summary>A draft plan with one priced item, split into a single instalment of the whole price.</summary>
    private async Task<(Guid PlanId, Guid InstallmentId, Guid UserId)> DraftPlanAsync(decimal price = 3000m)
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures",
            new { nameAr = "تاج", nameEn = "Crown", priceEgp = price });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var userId = patient.User!.Id;
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        Assert.Equal("Draft", plan["status"].GetString());
        var split = await DoctorSession.PostAsync($"{Installments(plan.Id)}/split",
            new { count = 1, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        return (plan.Id, split["installments"][0].GetProperty("id").GetGuid(), userId);
    }

    /// <summary>What the desk's balances screen says the patient has paid: the place a draft payment went missing from.</summary>
    private async Task<decimal> PaidAsync(Guid userId)
    {
        var response = await ClinicAdmin.GetAsync("/api/v1/dashboard/patients/balances");
        Assert.Equal(200, response.StatusCode);
        var row = response.Body.EnumerateArray().Single(e => e.GetProperty("userId").GetGuid() == userId);
        return row.GetProperty("paidEgp").GetDecimal();
    }

    private Task<int> PaymentRowsAsync(Guid planId) => World.WithDbAsync(d =>
        d.TreatmentPlanPayments.AsNoTracking().CountAsync(p => p.PlanId == planId));

    [Fact]
    public async Task A_draft_plan_takes_no_payment()
    {
        var (planId, installmentId, _) = await DraftPlanAsync();

        var refused = await Staff.PostAsync($"{Installments(planId)}/{installmentId}/payments", new { amountEgp = 500m });

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("PLAN_NOT_STARTED", refused.Code);
        // Nothing was written on the way to the refusal.
        Assert.Equal(0, await PaymentRowsAsync(planId));
    }

    [Fact]
    public async Task The_same_payment_succeeds_once_the_plan_is_started()
    {
        var (planId, installmentId, _) = await DraftPlanAsync();

        Assert.Equal(200, (await DoctorSession.PutAsync(Plan(planId), new { status = "Active" })).StatusCode);
        var paid = await Staff.PostAsync($"{Installments(planId)}/{installmentId}/payments", new { amountEgp = 500m });

        Assert.Equal(200, paid.StatusCode);
        Assert.Equal(1, await PaymentRowsAsync(planId));
    }

    [Fact]
    public async Task A_draft_that_already_holds_a_payment_can_cancel_it_and_still_be_started()
    {
        var (planId, installmentId, userId) = await DraftPlanAsync();

        // A payment taken before this rule: the plan is still a draft and the money is on it.
        var seeded = await World.WithDbAsync(async d =>
        {
            var payment = new TreatmentPlanPayment
            {
                ClinicId = Clinic.Id,
                PlanId = planId,
                InstallmentId = installmentId,
                AmountEgp = 500m,
                Method = PlanPaymentMethod.Cash,
                PaidOn = DateOnly.FromDateTime(Now),
                RecordedByUserId = ClinicAdmin.User!.Id,
                CreatedAt = Now,
            };
            d.TreatmentPlanPayments.Add(payment);
            await d.SaveChangesAsync();
            return payment.Id;
        });

        // The plan still reads: the payment is listed.
        var money = await Staff.GetAsync(Installments(planId));
        Assert.Equal(200, money.StatusCode);
        Assert.Contains(money["installments"][0].GetProperty("payments").EnumerateArray(),
            p => p.GetProperty("id").GetGuid() == seeded);

        // And it can still be cancelled, though the plan is a draft.
        var cancelled = await ClinicAdmin.PostAsync($"{Installments(planId)}/{installmentId}/payments/{seeded}/cancel",
            new { reason = "خطأ في التسجيل" });
        Assert.Equal(200, cancelled.StatusCode);

        // The plan can be started, and from then on its money is the patient's balance.
        Assert.Equal(200, (await DoctorSession.PutAsync(Plan(planId), new { status = "Active" })).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Installments(planId)}/{installmentId}/payments", new { amountEgp = 500m })).StatusCode);
        Assert.Equal(500m, await PaidAsync(userId));
    }
}
