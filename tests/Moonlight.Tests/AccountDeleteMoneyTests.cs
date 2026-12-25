using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Deleting a patient account never deletes money with it (Ahmed, Dec 22, 2026). A desk payment that sits on the patient
// rather than on one visit, any money recorded on a treatment plan, and any plan at all - which is part of the medical
// file and dies with the account cascade - all keep the account here for support, with the same 409 the visit history
// already answers.
public class AccountDeleteMoneyTests(PostgresFixture db) : Phase2TestBase(db)
{
    // A plan with nothing paid on it, on a patient who booked once so the clinic knows them.
    private async Task<Guid> PlanAsync(Session patient)
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = 3000m });
        Assert.Equal(201, procedure.StatusCode);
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
        // D8: a draft takes no payment, so the plan is started before its money is recorded.
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);
        return plan.Id;
    }

    [Fact]
    public async Task A_desk_payment_with_no_appointment_keeps_the_account()
    {
        var patient = await World.NewPatientAsync();
        // The desk records money for a patient the clinic knows: a booking is what puts them on its books. The booking
        // itself carries no price, so the money sits on the patient as credit, with no appointment behind it.
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var paid = await Staff.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/payments", new { amountEgp = 200m });
        Assert.Equal(201, paid.StatusCode);

        var refused = await patient.DeleteAsync("/api/v1/me");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("ACCOUNT_DELETE_REQUIRES_SUPPORT", refused.Code);
        var kept = await World.WithDbAsync(d => d.Payments.IgnoreQueryFilters()
            .AnyAsync(p => p.PatientUserId == patient.User.Id && p.AppointmentId == null));
        Assert.True(kept, "the patient-level payment row is still there");
    }

    [Fact]
    public async Task Money_recorded_on_a_plan_keeps_the_account()
    {
        var patient = await World.NewPatientAsync();
        var planId = await PlanAsync(patient);
        var split = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{planId}/installments/split", new { count = 1, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var installmentId = split["installments"][0].GetProperty("id").GetGuid();
        Assert.Equal(200, (await Staff.PostAsync($"/api/v1/dashboard/treatment-plans/{planId}/installments/{installmentId}/payments", new { amountEgp = 500m })).StatusCode);

        var refused = await patient.DeleteAsync("/api/v1/me");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("ACCOUNT_DELETE_REQUIRES_SUPPORT", refused.Code);
        Assert.True(await World.WithDbAsync(d => d.TreatmentPlanPayments.IgnoreQueryFilters().AnyAsync(p => p.InstallmentId == installmentId)));
    }

    [Fact]
    public async Task A_plan_with_nothing_paid_on_it_keeps_the_account_too()
    {
        var patient = await World.NewPatientAsync();
        var planId = await PlanAsync(patient);

        var refused = await patient.DeleteAsync("/api/v1/me");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("ACCOUNT_DELETE_REQUIRES_SUPPORT", refused.Code);
        Assert.NotNull(await World.WithDbAsync(d => d.TreatmentPlans.IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Id == planId)));
    }

    [Fact]
    public async Task A_patient_with_none_of_these_still_deletes()
    {
        var patient = await World.NewPatientAsync();

        Assert.Equal(204, (await patient.DeleteAsync("/api/v1/me")).StatusCode);
    }
}
