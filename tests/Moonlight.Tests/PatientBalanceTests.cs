using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// Item 9 of the clinic plan: the payments screen shows, per patient, what the visits charge, what was paid and what is
// still owed, and can be narrowed to the patients who owe.
public class PatientBalanceTests(PostgresFixture db) : Phase2TestBase(db)
{
    private sealed record Balance(Guid UserId, string Phone, decimal Total, decimal Paid, decimal Remaining);

    // A completed visit that carries the service's price, the way the desk books one: a bare booking has no service, and a
    // visit with no price charges nothing to owe.
    private async Task<(Guid Id, Session Patient)> PaidVisitAsync()
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        var done = await Staff.PostAsync($"{Dash(booked.Id)}/complete");
        Assert.Equal(200, done.StatusCode);
        return (booked.Id, patient);
    }

    // Item 10's money is part of the same balance: a plan's priced items are charged like a visit, and the plan payments
    // that still stand are money in hand.
    [Fact]
    public async Task A_treatment_plan_and_its_payments_join_the_patients_balance()
    {
        Enable(Moonlight.Api.Features.Flags.FeatureKeys.DentalPlans, Moonlight.Api.Features.Flags.FeatureKeys.DentalInstallments);
        var (_, patient) = await PaidVisitAsync();
        var userId = patient.User!.Id;
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = 2000m });
        Assert.Equal(201, procedure.StatusCode);
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        var planId = plan.Id;
        // A plan is a charge once the clinic makes it active: a draft is not in the balance (Ahmed, Dec 19, 2026).
        var activated = await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{planId}", new { status = "Active" });
        Assert.Equal(200, activated.StatusCode);
        var split = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{planId}/installments/split", new { count = 2, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var firstId = split["installments"][0].GetProperty("id").GetGuid();

        var recorded = await Staff.PostAsync($"/api/v1/dashboard/treatment-plans/{planId}/installments/{firstId}/payments", new { amountEgp = 500 });
        Assert.Equal(200, recorded.StatusCode);

        // The class shares one database, so the row is this patient's.
        var row = Assert.Single(await BalancesAsync(), r => r.UserId == userId);
        Assert.Equal(2300m, row.Total); // the completed visit at 300 plus the plan's priced item at 2000
        Assert.Equal(500m, row.Paid);
        Assert.Equal(1800m, row.Remaining);

        // A cancelled plan payment keeps its row but stops being money in hand.
        var paymentId = recorded["installments"][0].GetProperty("payments")[0].GetProperty("id").GetGuid();
        var cancelled = await ClinicAdmin.PostAsync($"/api/v1/dashboard/treatment-plans/{planId}/installments/{firstId}/payments/{paymentId}/cancel", new { reason = "خطأ في التسجيل" });
        Assert.Equal(200, cancelled.StatusCode);

        row = Assert.Single(await BalancesAsync(), r => r.UserId == userId);
        Assert.Equal(0m, row.Paid);
        Assert.Equal(2300m, row.Remaining);
    }

    // A draft plan is not a charge yet: it becomes one when the clinic makes it active.
    [Fact]
    public async Task A_draft_plan_is_not_charged_until_the_clinic_makes_it_active()
    {
        Enable(Moonlight.Api.Features.Flags.FeatureKeys.DentalPlans);
        var (_, patient) = await PaidVisitAsync();
        var userId = patient.User!.Id;
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = 2000m });
        Assert.Equal(201, procedure.StatusCode);
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);

        var draft = Assert.Single(await BalancesAsync(), r => r.UserId == userId);
        Assert.Equal(300m, draft.Total);

        var active = await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" });
        Assert.Equal(200, active.StatusCode);

        var charged = Assert.Single(await BalancesAsync(), r => r.UserId == userId);
        Assert.Equal(2300m, charged.Total);
    }

    // A priced procedure on the chart is a charge, and the same procedure on the same tooth in a plan does not count it twice.
    [Fact]
    public async Task A_priced_chart_procedure_is_charged_once_even_when_a_plan_carries_it()
    {
        Enable(Moonlight.Api.Features.Flags.FeatureKeys.DentalPlans, Moonlight.Api.Features.Flags.FeatureKeys.PatientRecords);
        var (_, patient) = await PaidVisitAsync();
        var userId = patient.User!.Id;
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "حشو", nameEn = "Filling", priceEgp = 500m });
        Assert.Equal(201, procedure.StatusCode);

        var onTheChart = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 36, procedureId = procedure.Id, condition = "Caries", status = "Done" });
        Assert.Equal(201, onTheChart.StatusCode);

        var planned = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, planned.StatusCode);
        await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{planned.Id}", new { status = "Active" });

        // 300 for the visit and 500 for the filling, not 500 twice.
        var row = Assert.Single(await BalancesAsync(), r => r.UserId == userId);
        Assert.Equal(800m, row.Total);

        // A second tooth with the same filling is its own charge.
        var otherTooth = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 37, procedureId = procedure.Id, condition = "Caries", status = "Done" });
        Assert.Equal(201, otherTooth.StatusCode);
        Assert.Equal(1300m, Assert.Single(await BalancesAsync(), r => r.UserId == userId).Total);
    }

    // A procedure on the chart is a charge once it is done: planned or in progress is not owed yet (Ahmed, Dec 19, 2026).
    [Fact]
    public async Task A_chart_procedure_is_charged_only_when_it_is_done()
    {
        Enable(Moonlight.Api.Features.Flags.FeatureKeys.PatientRecords);
        var (_, patient) = await PaidVisitAsync();
        var userId = patient.User!.Id;
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "حشو", nameEn = "Filling", priceEgp = 500m });
        Assert.Equal(201, procedure.StatusCode);

        var planned = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 36, procedureId = procedure.Id, condition = "Caries", status = "Planned" });
        Assert.Equal(201, planned.StatusCode);
        // The visit alone: the planned filling is not owed yet.
        Assert.Equal(300m, Assert.Single(await BalancesAsync(), r => r.UserId == userId).Total);

        // The chart update carries the whole entry, not just the new state.
        var started = await DoctorSession.PutAsync($"/api/v1/dashboard/chart/{planned.Id}", new { tooth = 36, procedureId = procedure.Id, condition = "Caries", status = "InProgress" });
        Assert.Equal(200, started.StatusCode);
        Assert.Equal(300m, Assert.Single(await BalancesAsync(), r => r.UserId == userId).Total);

        var done = await DoctorSession.PutAsync($"/api/v1/dashboard/chart/{planned.Id}", new { tooth = 36, procedureId = procedure.Id, condition = "Caries", status = "Done" });
        Assert.Equal(200, done.StatusCode);
        Assert.Equal(800m, Assert.Single(await BalancesAsync(), r => r.UserId == userId).Total);
    }

    private async Task<List<Balance>> BalancesAsync(string query = "")
    {
        var response = await ClinicAdmin.GetAsync($"/api/v1/dashboard/patients/balances{query}");
        Assert.Equal(200, response.StatusCode);
        return response.Body.EnumerateArray().Select(e => new Balance(
            e.GetProperty("userId").GetGuid(),
            e.GetProperty("phone").GetString()!,
            e.GetProperty("totalEgp").GetDecimal(),
            e.GetProperty("paidEgp").GetDecimal(),
            e.GetProperty("remainingEgp").GetDecimal())).ToList();
    }

    [Fact]
    public async Task A_visit_nobody_paid_for_is_owed_in_full()
    {
        var (_, patient) = await PaidVisitAsync();

        var row = Assert.Single(await BalancesAsync("?onlyOwing=true"));
        Assert.Equal(patient.User!.Id, row.UserId);
        Assert.Equal(300m, row.Total);
        Assert.Equal(0m, row.Paid);
        Assert.Equal(300m, row.Remaining);
    }

    [Fact]
    public async Task Recording_the_cash_takes_the_patient_off_the_owing_list()
    {
        var (id, patient) = await PaidVisitAsync();

        var paid = await Staff.PostAsync($"{Dash(id)}/mark-paid");
        Assert.Equal(200, paid.StatusCode);

        Assert.Empty(await BalancesAsync("?onlyOwing=true"));
        var row = Assert.Single(await BalancesAsync());
        Assert.Equal(patient.User!.Id, row.UserId);
        Assert.Equal(300m, row.Total);
        Assert.Equal(300m, row.Paid);
        Assert.Equal(0m, row.Remaining);
    }

    [Fact]
    public async Task A_visit_the_patient_never_arrived_for_is_not_a_debt()
    {
        var patient = await World.NewPatientAsync();
        var id = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(3)));
        // The desk cancels it: the visit charges nothing, so the patient has no balance at all.
        await World.WithDbAsync(async d =>
        {
            var appointment = await d.Appointments.FirstAsync(a => a.Id == id);
            appointment.Status = AppointmentStatus.Cancelled;
            await d.SaveChangesAsync();
            return true;
        });

        Assert.Empty(await BalancesAsync());
    }

    [Fact]
    public async Task The_owing_list_can_be_searched_by_the_patients_phone()
    {
        var (_, first) = await PaidVisitAsync();
        var (_, second) = await PaidVisitAsync();

        var rows = await BalancesAsync($"?onlyOwing=true&search={first.User!.Phone}");
        var row = Assert.Single(rows);
        Assert.Equal(first.User.Id, row.UserId);
        Assert.NotEqual(second.User!.Id, row.UserId);
    }

    [Fact]
    public async Task Another_clinics_patients_are_not_in_the_list()
    {
        await PaidVisitAsync();
        var other = await World.NewClinicAsync();
        var otherStaff = await World.LoginAsync(await World.NewStaffAsync(other, isAdmin: true));

        var response = await otherStaff.GetAsync("/api/v1/dashboard/patients/balances?onlyOwing=true");
        Assert.Equal(200, response.StatusCode);
        Assert.Empty(response.Body.EnumerateArray());
    }
}
