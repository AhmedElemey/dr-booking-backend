using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A whole refund takes the same row lock on the payment that the partial refund takes (Ahmed, Dec 21, 2026): a whole
// refund and a part of the same payment can arrive at the same moment, and neither may write a refund row from a
// remainder the other one already gave back.
public class FullRefundLockTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Payments = "/api/v1/dashboard/payments";

    // A visit the desk collected for: booked, completed and paid in cash, which is what a refund at the desk reverses.
    private async Task<(Guid AppointmentId, Guid PaymentId)> PaidVisitAsync(decimal price = 300m)
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/complete")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/mark-paid")).StatusCode);
        var paymentId = await World.WithDbAsync(d => d.Payments.AsNoTracking()
            .Where(p => p.AppointmentId == booked.Id && p.Status == PaymentStatus.Paid)
            .Select(p => p.Id)
            .FirstAsync());
        return (booked.Id, paymentId);
    }

    private Task<Resp> RefundWholeAsync(Guid paymentId, string? reason = "استرداد كامل") =>
        ClinicAdmin.PostAsync($"{Payments}/{paymentId}/refund", new { reason });

    private Task<Resp> RefundPartAsync(Guid paymentId, decimal amount, string reason, Guid? appointmentId = null) =>
        ClinicAdmin.PostAsync($"{Payments}/{paymentId}/partial-refund", new { amountEgp = amount, reason, appointmentId });

    private Task<Payment> PaymentAsync(Guid id) =>
        World.WithDbAsync(d => d.Payments.AsNoTracking().FirstAsync(p => p.Id == id));

    private Task<List<PaymentRefund>> RefundsAsync(Guid paymentId) =>
        World.WithDbAsync(d => d.PaymentRefunds.AsNoTracking().Where(r => r.PaymentId == paymentId).OrderBy(r => r.CreatedAt).ToListAsync());

    private static decimal Money(JsonElement element, string name) => element.GetProperty(name).GetDecimal();

    [Fact]
    public async Task A_whole_refund_and_a_part_at_the_same_moment_never_give_back_more_than_was_paid()
    {
        Enable(FeatureKeys.PartialRefund);
        var (appointmentId, paymentId) = await PaidVisitAsync();

        // Both calls read the same payment at the same moment. Without the lock the whole refund would carry the amount
        // it read before the part was written, and the two refund rows would add up to more than the clinic took.
        var answers = await Task.WhenAll(
            RefundWholeAsync(paymentId),
            RefundPartAsync(paymentId, 300m, "الكل", appointmentId));

        Assert.Single(answers, r => r.StatusCode == 200);
        Assert.Single(answers, r => r.StatusCode == 409);

        var payment = await PaymentAsync(paymentId);
        var rows = await RefundsAsync(paymentId);
        // One refund landed, and what it gave back is what the clinic took, never more.
        Assert.Single(rows);
        Assert.Equal(300m, rows.Sum(r => r.AmountEgp));
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Equal(300m, payment.RefundedEgp);
    }

    [Fact]
    public async Task The_whole_refund_gives_back_only_what_is_left_after_a_part()
    {
        Enable(FeatureKeys.PartialRefund);
        var (appointmentId, paymentId) = await PaidVisitAsync();

        Assert.Equal(200, (await RefundPartAsync(paymentId, 100m, "جزء", appointmentId)).StatusCode);

        var whole = await RefundWholeAsync(paymentId);
        Assert.Equal(200, whole.StatusCode);
        Assert.Equal("Refunded", whole["status"].GetString());
        Assert.Equal(300m, Money(whole.Body, "refundedEgp"));
        Assert.Equal(0m, Money(whole.Body, "remainingEgp"));

        var payment = await PaymentAsync(paymentId);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        // The amount the desk recorded is untouched: the refunds are rows of their own.
        Assert.Equal(300m, payment.AmountEgp);
        Assert.Equal(300m, payment.RefundedEgp);

        var rows = await RefundsAsync(paymentId);
        Assert.Equal(2, rows.Count);
        Assert.Equal(100m, rows[0].AmountEgp);
        // The whole refund's row is the remainder, not the payment's amount: it is read under the lock, after the part.
        Assert.Equal(200m, rows[1].AmountEgp);
        Assert.Equal(300m, rows.Sum(r => r.AmountEgp));
    }

    [Fact]
    public async Task A_payment_already_given_back_whole_is_not_refunded_twice()
    {
        var (_, paymentId) = await PaidVisitAsync();

        Assert.Equal(200, (await RefundWholeAsync(paymentId)).StatusCode);

        var again = await RefundWholeAsync(paymentId);
        Assert.Equal(409, again.StatusCode);

        var rows = await RefundsAsync(paymentId);
        Assert.Single(rows);
        Assert.Equal(300m, rows[0].AmountEgp);
    }
}
