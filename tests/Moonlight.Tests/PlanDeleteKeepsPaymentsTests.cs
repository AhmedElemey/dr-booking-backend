using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Money recorded on a treatment plan is never deleted with the plan or with its installment (Ahmed, Dec 22, 2026). A
// recorded payment is cancelled, never removed, so a plan or an installment that carries any payment row - whatever the
// payment's state - refuses the delete with its own 409 instead of cascading the money rows away.
public class PlanDeleteKeepsPaymentsTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<Guid> PlanAsync(int daysAhead = 2)
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = 3000m });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(daysAhead)));
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        // D8: a draft takes no payment, so the plan is started before its money is recorded.
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);
        return plan.Id;
    }

    private static string Plan(Guid planId) => $"/api/v1/dashboard/treatment-plans/{planId}";

    private static string Installments(Guid planId) => $"{Plan(planId)}/installments";

    // One installment of the whole plan, and the money recorded against it: what a delete must refuse to cascade away.
    private async Task<(Guid InstallmentId, Guid PaymentId)> PaidInstallmentAsync(Guid planId, bool cancel = false)
    {
        var split = await DoctorSession.PostAsync($"{Installments(planId)}/split", new { count = 1, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var installmentId = split["installments"][0].GetProperty("id").GetGuid();
        var paid = await Staff.PostAsync($"{Installments(planId)}/{installmentId}/payments", new { amountEgp = 500m });
        Assert.Equal(200, paid.StatusCode);
        var paymentId = await World.WithDbAsync(d => d.TreatmentPlanPayments.AsNoTracking()
            .Where(p => p.InstallmentId == installmentId)
            .Select(p => p.Id)
            .FirstAsync());
        if (cancel)
        {
            // Cancelling needs the clinic admin, and it keeps the row: a cancelled payment is still money the clinic kept.
            var cancelled = await ClinicAdmin.PostAsync($"{Installments(planId)}/{installmentId}/payments/{paymentId}/cancel", new { reason = "اتسجلت بالغلط" });
            Assert.Equal(200, cancelled.StatusCode);
            Assert.Equal("Cancelled", (await World.WithDbAsync(d => d.TreatmentPlanPayments.AsNoTracking().FirstAsync(p => p.Id == paymentId))).Status.ToString());
        }

        return (installmentId, paymentId);
    }

    // A plan with one installment and a desk payment allocated to it: money that touched the plan without being a
    // treatment plan payment row, which is the hole Claude found on #282 (Ahmed, Dec 22, 2026).
    private async Task<(Guid PlanId, Guid InstallmentId, Guid PaymentId)> AllocatedInstallmentAsync(int daysAhead = 2)
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = 3000m });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(daysAhead)));
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        // D8: a draft takes no payment, so the plan is started before its money is recorded.
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);
        var split = await DoctorSession.PostAsync($"{Installments(plan.Id)}/split", new { count = 1, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var installmentId = split["installments"][0].GetProperty("id").GetGuid();
        // The desk takes money for that installment: the allocation is a row of its own, not a treatment plan payment.
        var paid = await ClinicAdmin.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/payments", new { amountEgp = 500m, installmentId, method = "Cash" });
        Assert.Equal(201, paid.StatusCode);
        var paymentId = await World.WithDbAsync(d => d.PaymentAllocations.AsNoTracking()
            .Where(a => a.InstallmentId == installmentId)
            .Select(a => a.PaymentId)
            .FirstAsync());
        return (plan.Id, installmentId, paymentId);
    }

    [Fact]
    public async Task A_draft_plan_with_a_paid_payment_refuses_the_delete()
    {
        var planId = await PlanAsync();
        var (_, paymentId) = await PaidInstallmentAsync(planId);

        var refused = await DoctorSession.DeleteAsync(Plan(planId));

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("PLAN_HAS_PAYMENTS", refused.Code);
        Assert.NotNull(await World.WithDbAsync(d => d.TreatmentPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == planId)));
        var payment = await World.WithDbAsync(d => d.TreatmentPlanPayments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paymentId));
        Assert.NotNull(payment);
        Assert.Equal(PlanPaymentStatus.Recorded, payment!.Status);
    }

    [Fact]
    public async Task A_draft_plan_with_a_cancelled_payment_refuses_the_delete_too()
    {
        var planId = await PlanAsync();
        var (_, paymentId) = await PaidInstallmentAsync(planId, cancel: true);

        var refused = await DoctorSession.DeleteAsync(Plan(planId));

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("PLAN_HAS_PAYMENTS", refused.Code);
        var payment = await World.WithDbAsync(d => d.TreatmentPlanPayments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paymentId));
        Assert.NotNull(payment);
        Assert.Equal(PlanPaymentStatus.Cancelled, payment!.Status);
    }

    [Fact]
    public async Task A_plan_with_no_payments_still_deletes()
    {
        var planId = await PlanAsync();

        Assert.Equal(204, (await DoctorSession.DeleteAsync(Plan(planId))).StatusCode);

        Assert.Null(await World.WithDbAsync(d => d.TreatmentPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == planId)));
    }

    [Fact]
    public async Task An_installment_with_a_paid_or_cancelled_payment_answers_409()
    {
        var paidPlan = await PlanAsync();
        var (paidInstallment, paidPaymentId) = await PaidInstallmentAsync(paidPlan);
        var paid = await DoctorSession.DeleteAsync($"{Installments(paidPlan)}/{paidInstallment}");
        Assert.Equal(409, paid.StatusCode);
        Assert.Equal("INSTALLMENT_HAS_PAYMENTS", paid.Code);
        Assert.NotNull(await World.WithDbAsync(d => d.TreatmentPlanPayments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paidPaymentId)));

        // Another day: two plans booking the same doctor at the same hour would collide on no_overlapping_slots.
        var cancelledPlan = await PlanAsync(daysAhead: 3);
        var (cancelledInstallment, cancelledPaymentId) = await PaidInstallmentAsync(cancelledPlan, cancel: true);
        var cancelled = await DoctorSession.DeleteAsync($"{Installments(cancelledPlan)}/{cancelledInstallment}");
        Assert.Equal(409, cancelled.StatusCode);
        Assert.Equal("INSTALLMENT_HAS_PAYMENTS", cancelled.Code);
        Assert.NotNull(await World.WithDbAsync(d => d.TreatmentPlanPayments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == cancelledPaymentId)));
    }

    [Fact]
    public async Task A_draft_plan_with_money_allocated_to_an_installment_refuses_the_delete()
    {
        var (planId, installmentId, paymentId) = await AllocatedInstallmentAsync();

        var refused = await DoctorSession.DeleteAsync(Plan(planId));

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("PLAN_HAS_ALLOCATIONS", refused.Code);
        Assert.NotNull(await World.WithDbAsync(d => d.TreatmentPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == planId)));
        Assert.NotNull(await World.WithDbAsync(d => d.PaymentAllocations.AsNoTracking()
            .FirstOrDefaultAsync(a => a.InstallmentId == installmentId && a.PaymentId == paymentId)));
    }

    [Fact]
    public async Task An_installment_with_money_allocated_to_it_answers_409()
    {
        var (planId, installmentId, paymentId) = await AllocatedInstallmentAsync(daysAhead: 4);

        var refused = await DoctorSession.DeleteAsync($"{Installments(planId)}/{installmentId}");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("INSTALLMENT_HAS_ALLOCATIONS", refused.Code);
        Assert.NotNull(await World.WithDbAsync(d => d.TreatmentPlanInstallments.AsNoTracking().FirstOrDefaultAsync(i => i.Id == installmentId)));
        Assert.NotNull(await World.WithDbAsync(d => d.PaymentAllocations.AsNoTracking()
            .FirstOrDefaultAsync(a => a.InstallmentId == installmentId && a.PaymentId == paymentId)));
    }

    // The same plan, with the committed allocation taken back out so only the payment row is left: what a desk payment
    // that lands mid-delete points at.
    private async Task<(Guid PlanId, Guid InstallmentId, Guid PaymentId)> PaymentWaitingToAllocateAsync(int daysAhead)
    {
        var (planId, installmentId, paymentId) = await AllocatedInstallmentAsync(daysAhead);
        Assert.Equal(1, await World.WithDbAsync(d => d.PaymentAllocations.Where(a => a.InstallmentId == installmentId).ExecuteDeleteAsync()));
        return (planId, installmentId, paymentId);
    }

    // The allocation row exists but is not committed yet, which is exactly the moment the delete's check cannot see it.
    private async Task<(IServiceScope Scope, MoonlightDbContext Db, Task<Resp> Delete)> DeleteWhileAllocationLandsAsync(
        Guid planId, Guid installmentId, Guid paymentId, Func<Task<Resp>> delete)
    {
        var scope = Factory.Services.CreateScope();
        var late = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        await late.Database.BeginTransactionAsync();
        await late.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO payment_allocations (id, clinic_id, payment_id, installment_id, amount_egp, created_at)
            SELECT gen_random_uuid(), p.clinic_id, p.id, {installmentId}, 0.01, now() FROM payments p WHERE p.id = {paymentId}
            """);
        var running = Task.Run(delete);
        // Long enough for the delete to pass its check and wait on the row this transaction holds.
        await Task.Delay(TimeSpan.FromSeconds(2));
        return (scope, late, running);
    }

    [Fact]
    public async Task Deleting_an_installment_while_a_payment_lands_answers_409_not_500()
    {
        var (planId, installmentId, paymentId) = await PaymentWaitingToAllocateAsync(daysAhead: 6);
        var (scope, late, running) = await DeleteWhileAllocationLandsAsync(
            planId, installmentId, paymentId, () => DoctorSession.DeleteAsync($"{Installments(planId)}/{installmentId}"));
        using var _ = scope;
        await using var tx = late.Database.CurrentTransaction!;
        await tx.CommitAsync();
        var refused = await running;

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("INSTALLMENT_HAS_ALLOCATIONS", refused.Code);
        Assert.NotNull(await World.WithDbAsync(d => d.TreatmentPlanInstallments.AsNoTracking().FirstOrDefaultAsync(i => i.Id == installmentId)));
        Assert.NotNull(await World.WithDbAsync(d => d.PaymentAllocations.AsNoTracking().FirstOrDefaultAsync(a => a.InstallmentId == installmentId)));
    }

    [Fact]
    public async Task Deleting_a_plan_while_a_payment_lands_answers_409_not_500()
    {
        var (planId, installmentId, paymentId) = await PaymentWaitingToAllocateAsync(daysAhead: 8);
        var (scope, late, running) = await DeleteWhileAllocationLandsAsync(
            planId, installmentId, paymentId, () => DoctorSession.DeleteAsync(Plan(planId)));
        using var _ = scope;
        await using var tx = late.Database.CurrentTransaction!;
        await tx.CommitAsync();
        var refused = await running;

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("PLAN_HAS_ALLOCATIONS", refused.Code);
        Assert.NotNull(await World.WithDbAsync(d => d.TreatmentPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == planId)));
    }

    [Fact]
    public async Task An_installment_with_no_payment_still_deletes()
    {
        var planId = await PlanAsync();
        var split = await DoctorSession.PostAsync($"{Installments(planId)}/split", new { count = 2, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var installmentId = split["installments"][0].GetProperty("id").GetGuid();

        Assert.Equal(200, (await DoctorSession.DeleteAsync($"{Installments(planId)}/{installmentId}")).StatusCode);

        Assert.Null(await World.WithDbAsync(d => d.TreatmentPlanInstallments.AsNoTracking().FirstOrDefaultAsync(i => i.Id == installmentId)));
    }
}
