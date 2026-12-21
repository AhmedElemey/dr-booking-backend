using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The agenda and the queue read a visit's money from two grouped queries now, not from its loaded payment rows. A visit
// covered by a desk payment carries an allocation and no payment of its own, and it has to read Paid (Ahmed, Dec 20, 2026).
public sealed class DashboardPaymentSnapshotTests(PostgresFixture db) : Phase2TestBase(
    db,
    new Dictionary<string, string?> { ["Jwt:AccessTokenMinutes"] = "2880" })
{
    // Keep the queue appointment on the clinic-local day regardless of when CI runs.
    protected override DateTimeOffset? PinnedNow
    {
        get
        {
            var cairoNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Cairo);
            var noon = new DateTime(cairoNow.Year, cairoNow.Month, cairoNow.Day, 12, 0, 0, DateTimeKind.Unspecified);
            return new DateTimeOffset(noon, Cairo.GetUtcOffset(noon));
        }
    }

    private static string Today()
    {
        var today = ClinicTime.LocalDate(Now, Cairo);
        return $"from={today:yyyy-MM-dd}&to={today.AddDays(2):yyyy-MM-dd}";
    }

    // What the desk does when it collects for a visit: one payment against the patient, put on the visit through an
    // allocation, so the visit itself carries no payment row.
    private Task<Guid> DeskPaymentCoveringAsync(Guid appointmentId, decimal amount) =>
        World.WithDbAsync(async d =>
        {
            var payment = new Payment
            {
                ClinicId = Clinic.Id,
                AppointmentId = null,
                AmountEgp = amount,
                Status = PaymentStatus.Paid,
                Method = PaymentMethod.Cash,
                Provider = "cash",
                CreatedAt = Now,
                PaidAt = Now,
            };
            d.Payments.Add(payment);
            d.PaymentAllocations.Add(new PaymentAllocation
            {
                ClinicId = Clinic.Id,
                Payment = payment,
                AppointmentId = appointmentId,
                AmountEgp = amount,
                CreatedAt = Now,
            });
            await d.SaveChangesAsync();
            return payment.Id;
        });

    private async Task<Guid> VisitAsync(TimeSpan fromNow)
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(fromNow);
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        return booked.Id;
    }

    [Fact]
    public async Task A_visit_covered_by_a_desk_payment_reads_paid_in_the_agenda()
    {
        var id = await VisitAsync(TimeSpan.FromDays(1));
        await DeskPaymentCoveringAsync(id, Service.PriceEgp ?? 0m);

        var list = await Staff.GetAsync($"/api/v1/dashboard/appointments?{Today()}");
        Assert.Equal(200, list.StatusCode);
        var row = list["items"].EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);
        Assert.Equal("Paid", row.GetProperty("paymentStatus").GetString());
    }

    [Fact]
    public async Task A_visit_covered_by_a_desk_payment_reads_paid_in_the_queue()
    {
        Enable(FeatureKeys.LiveQueue);
        var id = await VisitAsync(TimeSpan.FromHours(2));
        await DeskPaymentCoveringAsync(id, Service.PriceEgp ?? 0m);

        var queue = await Staff.GetAsync("/api/v1/dashboard/appointments/queue");
        Assert.Equal(200, queue.StatusCode);
        var row = queue.Body.EnumerateArray().Single(i => i.GetProperty("appointment").GetProperty("id").GetGuid() == id);
        Assert.Equal("Paid", row.GetProperty("appointment").GetProperty("paymentStatus").GetString());
    }
}
