using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Removing a slot must never take a visit with it (Ahmed, Dec 21, 2026). appointments.slot_id is OnDelete(Cascade), so a
// slot deleted while a visit points at it erases that visit, and every money view reads a payment through its visit: the
// payment, its refunds and its place in the revenue report leave the books with it. The only slot that goes is one no
// visit points at.
public class SlotDeleteKeepsVisitsTests(PostgresFixture db) : Phase2TestBase(db)
{
    private string Slots => $"/api/v1/dashboard/doctors/{Doctor.Id}/slots";

    // The revenue and payments screens read a window around today: three hours of test clock can cross midnight.
    private string Window()
    {
        var today = Today(Now);
        return $"from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}";
    }

    private static decimal Money(JsonElement element, string name)
    {
        var hit = element.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        Assert.True(
            hit.Name is not null,
            $"{name} is not in the answer, which carries: {string.Join(", ", element.EnumerateObject().Select(p => p.Name))}");
        return hit.Value.GetDecimal();
    }

    [Fact]
    public async Task A_cancelled_visit_keeps_its_slot_and_the_delete_is_refused()
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var appointmentId = await World.BookAsync(patient, slot);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(appointmentId)}/cancel", new { reason = "doctor unavailable" })).StatusCode);
        // Cancelling frees the slot, which is what made it deletable before: the slot reads Open with a visit on it.
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(slot.Id));

        var refused = await Staff.DeleteAsync($"{Slots}/{slot.Id}");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("SLOT_HAS_VISIT", refused.Code);
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(slot.Id));
        Assert.Single(await World.AppointmentsOfSlotAsync(slot.Id));
    }

    [Fact]
    public async Task A_completed_visit_with_a_refunded_payment_keeps_the_payment_on_the_books()
    {
        Enable(FeatureKeys.Reports);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        var appointmentId = booked.Id;
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(appointmentId)}/complete")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(appointmentId)}/mark-paid")).StatusCode);
        var paymentId = await World.WithDbAsync(d => d.Payments.AsNoTracking()
            .Where(p => p.AppointmentId == appointmentId && p.Status == PaymentStatus.Paid)
            .Select(p => p.Id)
            .FirstAsync());
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"/api/v1/dashboard/payments/{paymentId}/refund", new { reason = "دفعة بالغلط" })).StatusCode);

        var refused = await Staff.DeleteAsync($"{Slots}/{slot.Id}");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("SLOT_RESERVED", refused.Code);

        // The visit is still there, and so is its refunded payment - by id, on the payments screen and in the report.
        var appointment = await AppointmentAsync(appointmentId);
        Assert.Equal(AppointmentStatus.Completed, appointment.Status);
        var payment = await World.WithDbAsync(d => d.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paymentId));
        Assert.NotNull(payment);
        Assert.Equal(PaymentStatus.Refunded, payment!.Status);
        Assert.Equal(300m, payment.AmountEgp);

        var list = await ClinicAdmin.GetAsync($"/api/v1/dashboard/payments?{Window()}");
        Assert.Equal(200, list.StatusCode);
        var row = Assert.Single(list.Body.EnumerateArray().Where(p => p.GetProperty("id").GetGuid() == paymentId));
        Assert.Equal("Refunded", row.GetProperty("status").GetString());

        var revenue = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?{Window()}");
        Assert.Equal(200, revenue.StatusCode);
        Assert.Equal(300m, Money(revenue["totals"], "collectedEgp"));
        Assert.Equal(300m, Money(revenue["totals"], "refundsEgp"));
    }

    [Fact]
    public async Task A_live_visit_still_refuses_the_delete()
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        await World.BookAsync(patient, slot);

        var refused = await Staff.DeleteAsync($"{Slots}/{slot.Id}");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("SLOT_RESERVED", refused.Code);
        Assert.Equal(SlotStatus.Reserved, await World.SlotStatusAsync(slot.Id));
    }

    [Fact]
    public async Task A_slot_with_no_visit_deletes_as_it_did_before()
    {
        var slot = await SlotAsync(TimeSpan.FromHours(2));

        Assert.Equal(204, (await Staff.DeleteAsync($"{Slots}/{slot.Id}")).StatusCode);

        Assert.Null(await World.WithDbAsync(d => d.Slots.AsNoTracking().FirstOrDefaultAsync(s => s.Id == slot.Id)));
    }

    [Fact]
    public async Task The_day_delete_removes_only_the_free_slots_and_says_how_many_it_kept()
    {
        var free = await LocalSlotAsync(2, 10);
        var live = await LocalSlotAsync(2, 11);
        var cancelledSlot = await LocalSlotAsync(2, 12);
        // Two patients: one patient cannot hold two bookings with the same doctor on the same day.
        var first = await World.NewPatientAsync();
        var second = await World.NewPatientAsync();
        await World.BookAsync(first, live);
        var cancelled = await World.BookAsync(second, cancelledSlot);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(cancelled)}/cancel", new { reason = "doctor unavailable" })).StatusCode);
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(cancelledSlot.Id));

        var day = ClinicTime.LocalDate(free.StartsAt, Cairo);
        var range = await Staff.DeleteAsync($"{Slots}?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");

        Assert.Equal(200, range.StatusCode);
        Assert.Equal(1, range["deleted"].GetInt32());
        Assert.Equal(1, range["skippedReserved"].GetInt32());
        Assert.Equal(1, range["skippedWithVisit"].GetInt32());
        var remaining = await World.WithDbAsync(d => d.Slots.Where(s => s.DoctorId == Doctor.Id).Select(s => s.Id).ToListAsync());
        Assert.Equal(2, remaining.Count);
        Assert.Contains(live.Id, remaining);
        Assert.Contains(cancelledSlot.Id, remaining);
        Assert.DoesNotContain(free.Id, remaining);
        Assert.Single(await World.AppointmentsOfSlotAsync(cancelledSlot.Id));
    }
}
