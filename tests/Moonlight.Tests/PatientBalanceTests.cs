using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// Item 9 of the clinic plan: the payments screen shows, per patient, what the visits charge, what was paid and what is
// still owed, and can be narrowed to the patients who owe.
public class PatientBalanceTests(PostgresFixture db) : Phase2TestBase(db)
{
    private sealed record Balance(Guid UserId, string Phone, decimal Total, decimal Paid, decimal Remaining);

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
        var (_, patient, _) = await CompletedVisitAsync();

        var row = Assert.Single(await BalancesAsync("?onlyOwing=true"));
        Assert.Equal(patient.User!.Id, row.UserId);
        Assert.Equal(300m, row.Total);
        Assert.Equal(0m, row.Paid);
        Assert.Equal(300m, row.Remaining);
    }

    [Fact]
    public async Task Recording_the_cash_takes_the_patient_off_the_owing_list()
    {
        var (id, patient, _) = await CompletedVisitAsync();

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
        var (_, first, _) = await CompletedVisitAsync();
        var (_, second, _) = await CompletedVisitAsync();

        var rows = await BalancesAsync($"?onlyOwing=true&search={first.User!.Phone}");
        var row = Assert.Single(rows);
        Assert.Equal(first.User.Id, row.UserId);
        Assert.NotEqual(second.User!.Id, row.UserId);
    }

    [Fact]
    public async Task Another_clinics_patients_are_not_in_the_list()
    {
        await CompletedVisitAsync();
        var other = await World.NewClinicAsync();
        var otherStaff = await World.LoginAsync(await World.NewStaffAsync(other, isAdmin: true));

        var response = await otherStaff.GetAsync("/api/v1/dashboard/patients/balances?onlyOwing=true");
        Assert.Equal(200, response.StatusCode);
        Assert.Empty(response.Body.EnumerateArray());
    }
}
