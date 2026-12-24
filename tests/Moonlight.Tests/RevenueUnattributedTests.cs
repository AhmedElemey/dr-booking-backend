using System.Text.Json;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The revenue report's by-doctor table is read against the report's collected figure, so the money that belongs to no
// doctor has a row of its own instead of quietly missing from the table (Ahmed, Dec 22, 2026).
public class RevenueUnattributedTests(PostgresFixture db) : Phase2TestBase(db)
{
    [Fact]
    public async Task Money_that_belongs_to_no_doctor_has_its_own_row_and_the_table_adds_up()
    {
        Enable(FeatureKeys.Reports);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        await World.BookAsync(patient, slot);

        // The desk takes the money for the patient, not for one visit: the payment carries no appointment, which is how a
        // payment covering a plan or left as credit is written.
        await SetAsync(async d =>
        {
            d.Payments.Add(new Payment
            {
                ClinicId = Clinic.Id,
                AppointmentId = null,
                PatientUserId = patient.User!.Id,
                AmountEgp = 700m,
                Status = PaymentStatus.Paid,
                Method = PaymentMethod.Cash,
                Provider = "cash",
                CreatedAt = Now,
                PaidAt = Now,
            });
            await d.SaveChangesAsync();
        });

        var today = Today(Now);
        // The visit is two hours out, so late at night it lands on the next clinic-local day. The report has to cover the
        // day the visit is on, or its by-doctor table holds no visit at all and the doctor's row is missing from it.
        var visitDay = await LocalDateOfAsync(slot);
        // Both days go in as the API's own yyyy-MM-dd, never as a date the machine formats for us.
        var from = today.ToString("yyyy-MM-dd");
        var to = (visitDay > today ? visitDay : today).ToString("yyyy-MM-dd");
        var revenue = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={from}&to={to}");
        Assert.Equal(200, revenue.StatusCode);
        var totals = revenue["totals"];
        Assert.Equal(700m, totals.GetProperty("collectedEgp").GetDecimal());

        var rows = revenue["byDoctor"].EnumerateArray().ToList();
        var noDoctor = rows.Single(r => r.GetProperty("doctorId").ValueKind == JsonValueKind.Null);
        Assert.Equal(JsonValueKind.Null, noDoctor.GetProperty("name").ValueKind);
        Assert.Equal(700m, noDoctor.GetProperty("collectedEgp").GetDecimal());
        // Expected money is a visit's price and every visit names its doctor, so this row expects nothing.
        Assert.Equal(0m, noDoctor.GetProperty("expectedEgp").GetDecimal());

        // The whole point: the table totals what the report says the clinic collected.
        Assert.Equal(
            totals.GetProperty("collectedEgp").GetDecimal(),
            rows.Sum(r => r.GetProperty("collectedEgp").GetDecimal()));

        // Filtered to one doctor, the money with no doctor is nobody's row. The same two days as above, so the visit the
        // doctor's row comes from is in range here too and the empty row is a real answer, not an empty report.
        var doctorId = rows.Single(r => r.GetProperty("doctorId").ValueKind == JsonValueKind.String).GetProperty("doctorId").GetGuid();
        var mine = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={from}&to={to}&doctorId={doctorId}");
        Assert.Equal(200, mine.StatusCode);
        Assert.DoesNotContain(mine["byDoctor"].EnumerateArray(), r => r.GetProperty("doctorId").ValueKind == JsonValueKind.Null);
    }
}
