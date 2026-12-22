using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The clinic's payments are the clinic's. A payment the desk took against a patient account, with no visit to find it
// through, still belongs to the clinic it was taken in, and every screen that shows the clinic's money has to show it:
// it used to drop out of the payments list and the balances screen while the revenue report counted it, which is where a
// 1,300 difference on one day came from (Ahmed, Dec 22, 2026).
public class ClinicPaymentsVisibilityTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private Task<Guid> DeskPaymentAsync(Guid clinicId, Guid patientUserId, decimal amount, Guid? appointmentId = null, PaymentMethod method = PaymentMethod.Cash) =>
        World.WithDbAsync(async d =>
        {
            var payment = new Payment
            {
                ClinicId = clinicId,
                AppointmentId = appointmentId,
                PatientUserId = patientUserId,
                AmountEgp = amount,
                Status = PaymentStatus.Paid,
                Method = method,
                Provider = "cash",
                RecordedByUserId = ClinicAdmin.User!.Id,
                CreatedAt = Now,
                PaidAt = Now,
            };
            d.Payments.Add(payment);
            await d.SaveChangesAsync();
            return payment.Id;
        });

    private string LocalToday => ClinicTime.LocalDate(Now, Cairo).ToString("yyyy-MM-dd");

    [Fact]
    public async Task A_payment_on_a_patient_account_with_no_visit_shows_in_the_list_and_the_balances()
    {
        var patient = await World.NewPatientAsync();
        await DeskPaymentAsync(Clinic.Id, patient.User!.Id, 1300m, method: PaymentMethod.InstaPay);

        var list = await ClinicAdmin.GetAsync($"/api/v1/dashboard/payments?from={LocalToday}&to={LocalToday}");
        Assert.Equal(200, list.StatusCode);
        var row = Assert.Single(list.Body.EnumerateArray());
        Assert.Equal(1300m, row.GetProperty("amountEgp").GetDecimal());
        Assert.Equal("InstaPay", row.GetProperty("method").GetString());

        // The balances screen reads the same rows: a patient who paid at the desk is not a patient who paid nothing.
        var balances = await ClinicAdmin.GetAsync("/api/v1/dashboard/patients/balances");
        Assert.Equal(200, balances.StatusCode);
        var balance = balances.Body.EnumerateArray().Single(b => b.GetProperty("userId").GetGuid() == patient.User!.Id);
        Assert.Equal(1300m, balance.GetProperty("paidEgp").GetDecimal());
    }

    [Fact]
    public async Task The_payments_list_adds_up_to_the_revenue_report_for_the_same_period()
    {
        Enable(FeatureKeys.Reports);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromDays(1));
        var booking = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id });
        Assert.Equal(201, booking.StatusCode);
        await DeskPaymentAsync(Clinic.Id, patient.User!.Id, 300m, appointmentId: booking.Id);
        await DeskPaymentAsync(Clinic.Id, patient.User!.Id, 1300m);

        var list = await ClinicAdmin.GetAsync($"/api/v1/dashboard/payments?from={LocalToday}&to={LocalToday}");
        Assert.Equal(200, list.StatusCode);
        var fromTheList = list.Body.EnumerateArray().Sum(p => p.GetProperty("amountEgp").GetDecimal());

        var report = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={LocalToday}&to={LocalToday}");
        Assert.Equal(200, report.StatusCode);
        Assert.Equal(report.Body.GetProperty("totals").GetProperty("collectedEgp").GetDecimal(), fromTheList);
        Assert.Equal(1600m, fromTheList);
    }

    [Fact]
    public async Task Another_clinic_never_sees_the_payment()
    {
        var patient = await World.NewPatientAsync();
        await DeskPaymentAsync(Clinic.Id, patient.User!.Id, 1300m);

        var other = await World.NewClinicAsync("Other Clinic");
        var otherAdmin = await World.LoginAsync(await World.NewStaffAsync(other, isAdmin: true));

        var list = await otherAdmin.GetAsync($"/api/v1/dashboard/payments?from={LocalToday}&to={LocalToday}");
        Assert.Equal(200, list.StatusCode);
        Assert.Empty(list.Body.EnumerateArray());
    }

    [Fact]
    public async Task A_doctor_still_sees_only_the_money_of_his_own_visits_and_patients()
    {
        var patient = await World.NewPatientAsync();
        await DeskPaymentAsync(Clinic.Id, patient.User!.Id, 1300m);

        // The patient never visited this doctor, so none of that money is his to see: the widening is for the clinic's
        // screens, not for a doctor's (Ahmed, Dec 22, 2026).
        var list = await DoctorSession.GetAsync($"/api/v1/dashboard/payments?from={LocalToday}&to={LocalToday}");
        Assert.Equal(200, list.StatusCode);
        Assert.Empty(list.Body.EnumerateArray());
    }
}
