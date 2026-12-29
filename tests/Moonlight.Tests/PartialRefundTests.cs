using System.Text;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Part of a desk payment given back (Ahmed, Dec 21, 2026): the clinic admin refunds an amount, with a reason, and the
// payment keeps its row and its amount. It stays Paid until the parts add up to the whole, the refund shows in the
// revenue report on the day it was given back, the patient's balance goes up by it, and nothing is deleted or edited.
public class PartialRefundTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Payments = "/api/v1/dashboard/payments";

    // A visit the desk collected for: booked, completed and paid at the desk, which is where a partial refund happens.
    private async Task<(Guid AppointmentId, Guid PaymentId, Session Patient)> PaidVisitAsync(string? method = null, decimal price = 300m)
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/complete")).StatusCode);
        var paid = method is null
            ? await Staff.PostAsync($"{Dash(booked.Id)}/mark-paid")
            : await Staff.PostAsync($"{Dash(booked.Id)}/mark-paid", new { method });
        Assert.Equal(200, paid.StatusCode);
        var paymentId = await World.WithDbAsync(d => d.Payments.AsNoTracking()
            .Where(p => p.AppointmentId == booked.Id && p.Status == PaymentStatus.Paid)
            .Select(p => p.Id)
            .FirstAsync());
        return (booked.Id, paymentId, patient);
    }

    // A visit the desk closed without taking any money for it: there is nothing to give back against it.
    private async Task<Guid> UnpaidVisitAsync()
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/complete")).StatusCode);
        return booked.Id;
    }

    private Task<Resp> RefundAsync(Guid paymentId, decimal? amount, string? reason = "خصم متأخر", Guid? appointmentId = null, Session? session = null) =>
        (session ?? ClinicAdmin).PostAsync($"{Payments}/{paymentId}/partial-refund", new { amountEgp = amount, reason, appointmentId });

    private Task<Payment> PaymentAsync(Guid id) =>
        World.WithDbAsync(d => d.Payments.AsNoTracking().FirstAsync(p => p.Id == id));

    private Task<List<PaymentRefund>> RefundsAsync(Guid paymentId) =>
        World.WithDbAsync(d => d.PaymentRefunds.AsNoTracking().Where(r => r.PaymentId == paymentId).OrderBy(r => r.CreatedAt).ToListAsync());

    private static decimal Money(JsonElement element, string name)
    {
        var hit = element.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        Assert.True(
            hit.Name is not null,
            $"{name} is not in the answer, which carries: {string.Join(", ", element.EnumerateObject().Select(p => p.Name))}");
        return hit.Value.GetDecimal();
    }

    [Fact]
    public async Task Part_of_a_payment_goes_back_and_the_payment_stays_paid()
    {
        Enable(FeatureKeys.PartialRefund);
        var (appointmentId, paymentId, _) = await PaidVisitAsync();

        var refunded = await RefundAsync(paymentId, 100m, "خصم متأخر", appointmentId);
        Assert.Equal(200, refunded.StatusCode);
        Assert.Equal("Paid", refunded["status"].GetString());
        Assert.Equal(100m, Money(refunded.Body, "refundedEgp"));
        Assert.Equal(200m, Money(refunded.Body, "remainingEgp"));

        var payment = await PaymentAsync(paymentId);
        Assert.Equal(PaymentStatus.Paid, payment.Status);
        Assert.Equal(300m, payment.AmountEgp);
        Assert.Equal(100m, payment.RefundedEgp);
        Assert.Null(payment.RefundedAt);

        var row = Assert.Single(await RefundsAsync(paymentId));
        Assert.Equal(100m, row.AmountEgp);
        Assert.Equal(appointmentId, row.AppointmentId);
        Assert.Equal("خصم متأخر", row.Reason);
        Assert.Equal(ClinicAdmin.User!.Id, row.RefundedByUserId);

        // The clinic's audit log keeps the refund with its amount and reason.
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Entity == "payment" && a.EntityId == paymentId)
            .ToListAsync());
        var entry = Assert.Single(audit);
        Assert.Equal("refunded", entry.Action);
        Assert.Equal("خصم متأخر", entry.Reason);
        Assert.Contains("\"amountEgp\": 100", entry.AfterJson);
    }

    [Fact]
    public async Task Giving_back_the_rest_turns_the_payment_refunded_and_keeps_every_row()
    {
        Enable(FeatureKeys.PartialRefund);
        var (appointmentId, paymentId, _) = await PaidVisitAsync();

        Assert.Equal(200, (await RefundAsync(paymentId, 100m, "أول جزء", appointmentId)).StatusCode);
        var rest = await RefundAsync(paymentId, 200m, "الباقي", appointmentId);
        Assert.Equal(200, rest.StatusCode);
        Assert.Equal("Refunded", rest["status"].GetString());
        Assert.Equal(300m, Money(rest.Body, "refundedEgp"));
        Assert.Equal(0m, Money(rest.Body, "remainingEgp"));

        var payment = await PaymentAsync(paymentId);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Equal(300m, payment.RefundedEgp);
        Assert.NotNull(payment.RefundedAt);
        // Nothing was deleted or edited: the amount is the one the desk recorded.
        Assert.Equal(300m, payment.AmountEgp);

        var rows = await RefundsAsync(paymentId);
        Assert.Equal(2, rows.Count);
        Assert.Equal(100m, rows[0].AmountEgp);
        Assert.Equal(200m, rows[1].AmountEgp);
        Assert.All(rows, r => Assert.Equal(appointmentId, r.AppointmentId));
    }

    [Fact]
    public async Task The_amount_is_capped_by_what_is_left_on_the_payment_and_by_what_the_visit_was_paid()
    {
        Enable(FeatureKeys.PartialRefund);
        var (appointmentId, paymentId, _) = await PaidVisitAsync();

        // More than the whole payment, and more than what is left after a part has gone back.
        var tooMuch = await RefundAsync(paymentId, 301m, "خطأ", appointmentId);
        Assert.Equal(409, tooMuch.StatusCode);
        Assert.Equal("REFUND_EXCEEDS_PAID", tooMuch.Code);

        Assert.Equal(200, (await RefundAsync(paymentId, 250m, "جزء", appointmentId)).StatusCode);
        var overTheRest = await RefundAsync(paymentId, 51m, "خطأ", appointmentId);
        Assert.Equal(409, overTheRest.StatusCode);
        Assert.Equal("REFUND_EXCEEDS_PAID", overTheRest.Code);

        // Nothing above what was paid for the visit either: a visit nobody paid for has nothing to give back, even when
        // the payment the money would come out of still has some of its own.
        var unpaid = await UnpaidVisitAsync();
        var overTheVisit = await RefundAsync(paymentId, 1m, "زيارة من غير دفع", unpaid);
        Assert.Equal(409, overTheVisit.StatusCode);
        Assert.Equal("REFUND_EXCEEDS_PAID", overTheVisit.Code);

        // Zero, negative and a missing reason are plain validation, not a conflict.
        Assert.Equal(400, (await RefundAsync(paymentId, 0m, "صفر", appointmentId)).StatusCode);
        Assert.Equal(400, (await RefundAsync(paymentId, -5m, "سالب", appointmentId)).StatusCode);
        Assert.Equal(400, (await RefundAsync(paymentId, 10m, "   ", appointmentId)).StatusCode);
    }

    [Fact]
    public async Task Only_the_clinic_admin_refunds_and_only_a_paid_desk_payment()
    {
        Enable(FeatureKeys.PartialRefund);
        var (appointmentId, paymentId, _) = await PaidVisitAsync();

        // Reception and the visit's own doctor are both refused: the money is the clinic admin's decision.
        Assert.Equal(403, (await RefundAsync(paymentId, 50m, "خصم", appointmentId, Staff)).StatusCode);
        Assert.Equal(403, (await RefundAsync(paymentId, 50m, "خصم", appointmentId, DoctorSession)).StatusCode);

        // An online payment is the provider's money: it is refunded whole, never in parts.
        var online = await World.WithDbAsync(async d =>
        {
            var row = new Payment
            {
                ClinicId = Clinic.Id,
                AppointmentId = appointmentId,
                AmountEgp = 300m,
                Status = PaymentStatus.Paid,
                Method = PaymentMethod.Online,
                Provider = "paymob",
                CreatedAt = Now,
                PaidAt = Now,
            };
            d.Payments.Add(row);
            await d.SaveChangesAsync();
            return row.Id;
        });
        var refused = await RefundAsync(online, 50m, "خصم", appointmentId);
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("ONLINE_REFUND_DISABLED", refused.Code);

        // A payment that is already fully refunded has nothing left to give back.
        Assert.Equal(200, (await RefundAsync(paymentId, 300m, "كله", appointmentId)).StatusCode);
        var again = await RefundAsync(paymentId, 1m, "زيادة", appointmentId);
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("INVALID_TRANSITION", again.Code);
    }

    [Fact]
    public async Task With_the_switch_off_the_endpoint_is_feature_disabled()
    {
        var (appointmentId, paymentId, _) = await PaidVisitAsync();

        var refused = await RefundAsync(paymentId, 50m, "خصم", appointmentId);
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
        Assert.Equal(0m, (await PaymentAsync(paymentId)).RefundedEgp);
    }

    [Fact]
    public async Task The_refund_lands_in_the_revenue_report_on_its_own_day_and_in_the_csv()
    {
        Enable(FeatureKeys.Reports, FeatureKeys.PartialRefund);
        var (appointmentId, paymentId, _) = await PaidVisitAsync();
        var visitDay = Today(Now);

        // The money goes back the next day, so the two days are read apart.
        Factory.Clock.Advance(TimeSpan.FromDays(1));
        var refundDay = Today(Now);
        Assert.Equal(200, (await RefundAsync(paymentId, 100m, "خصم", appointmentId)).StatusCode);

        var onVisitDay = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={visitDay:yyyy-MM-dd}&to={visitDay:yyyy-MM-dd}");
        Assert.Equal(200, onVisitDay.StatusCode);
        Assert.Equal(0m, Money(onVisitDay["totals"], "refundsEgp"));

        var onRefundDay = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={refundDay:yyyy-MM-dd}&to={refundDay:yyyy-MM-dd}");
        Assert.Equal(200, onRefundDay.StatusCode);
        Assert.Equal(100m, Money(onRefundDay["totals"], "refundsEgp"));
        var day = Assert.Single(onRefundDay["series"].EnumerateArray());
        Assert.Equal(refundDay.ToString("yyyy-MM-dd"), day.GetProperty("period").GetString());
        Assert.Equal(100m, day.GetProperty("refundsEgp").GetDecimal());

        // The CSV carries the same refund in its own column for the same period.
        var csv = await ClinicAdmin.Client.GetAsync($"/api/v1/dashboard/reports/revenue?from={refundDay:yyyy-MM-dd}&to={refundDay:yyyy-MM-dd}&format=csv");
        Assert.Equal(200, (int)csv.StatusCode);
        var text = Encoding.UTF8.GetString((await csv.Content.ReadAsByteArrayAsync())[3..]);
        Assert.StartsWith("period,expectedEgp,collectedEgp,onlineEgp,cashEgp,instapayEgp,walletEgp,refundsEgp", text);
        var row = text.Split("\r\n").First(l => l.StartsWith(refundDay.ToString("yyyy-MM-dd"), StringComparison.Ordinal));
        Assert.Contains(",100.00,", row);
    }

    [Fact]
    public async Task Two_refunds_at_once_never_give_back_more_than_was_paid()
    {
        Enable(FeatureKeys.PartialRefund);
        var (appointmentId, paymentId, _) = await PaidVisitAsync();

        // Both calls read the same payment at the same moment. Without the row lock both would see the whole amount left
        // and give it back twice; with it, one goes through and the other is refused.
        var answers = await Task.WhenAll(
            RefundAsync(paymentId, 300m, "الأول", appointmentId),
            RefundAsync(paymentId, 300m, "التاني", appointmentId));

        Assert.Single(answers, r => r.StatusCode == 200);
        Assert.Single(answers, r => r.StatusCode == 409);

        var payment = await PaymentAsync(paymentId);
        Assert.Equal(300m, payment.RefundedEgp);
        Assert.Single(await RefundsAsync(paymentId));
    }

    [Fact]
    public async Task The_patient_balance_goes_up_by_what_went_back()
    {
        Enable(FeatureKeys.PartialRefund);
        var (appointmentId, paymentId, patient) = await PaidVisitAsync();

        var before = await ClinicAdmin.GetAsync("/api/v1/dashboard/patients/balances");
        Assert.Equal(200, before.StatusCode);
        var beforeRow = Row(before, patient.User!.Id);
        Assert.Equal(300m, Money(beforeRow, "paidEgp"));
        Assert.Equal(0m, Money(beforeRow, "remainingEgp"));

        Assert.Equal(200, (await RefundAsync(paymentId, 120m, "خصم", appointmentId)).StatusCode);

        var after = await ClinicAdmin.GetAsync("/api/v1/dashboard/patients/balances");
        var afterRow = Row(after, patient.User!.Id);
        Assert.Equal(180m, Money(afterRow, "paidEgp"));
        Assert.Equal(120m, Money(afterRow, "remainingEgp"));

        // The payment row itself is untouched.
        var payment = await PaymentAsync(paymentId);
        Assert.Equal(300m, payment.AmountEgp);
        Assert.Equal(PaymentStatus.Paid, payment.Status);
    }

    // The two refund endpoints answer the same question the same way: a payment outside the doctor's scope is a 404 from
    // both, and one inside his scope that he may not refund is a 403 from both. Before this, the partial refund checked
    // the admin role first and answered 403 where the whole refund answered 404 for the very same payment (the owner's
    // finding on the test build, 29 Dec 2026).
    [Fact]
    public async Task The_two_refund_endpoints_answer_a_doctor_the_same_way()
    {
        // The doctor's own visit, paid at the desk: inside his scope, but a refund is the clinic admin's decision.
        var (_, ownPaymentId, _) = await PaidVisitAsync();

        var ownPartial = await DoctorSession.PostAsync($"{Payments}/{ownPaymentId}/partial-refund", new { amountEgp = 50m, reason = "خصم متأخر" });
        Assert.Equal(403, ownPartial.StatusCode);
        Assert.Equal("FORBIDDEN", ownPartial.Code);
        var ownWhole = await DoctorSession.PostAsync($"{Payments}/{ownPaymentId}/refund", new { reason = "خصم متأخر" });
        Assert.Equal(403, ownWhole.StatusCode);
        Assert.Equal("FORBIDDEN", ownWhole.Code);

        // Another doctor's visit in the same clinic: outside his scope, so neither endpoint may confirm it exists.
        var otherDoctor = await World.NewDoctorAsync(Clinic, "Dr Other");
        var otherPatient = await World.NewPatientAsync();
        var otherSlot = await World.NewSlotAsync(otherDoctor, TimeSpan.FromHours(2));
        var otherBooked = await otherPatient.PostAsync("/api/v1/appointments", new { slotId = otherSlot.Id, serviceId = Service.Id });
        Assert.Equal(201, otherBooked.StatusCode);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(otherBooked.Id)}/complete")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(otherBooked.Id)}/mark-paid")).StatusCode);
        var foreignPaymentId = await World.WithDbAsync(d => d.Payments.AsNoTracking()
            .Where(p => p.AppointmentId == otherBooked.Id && p.Status == PaymentStatus.Paid)
            .Select(p => p.Id)
            .FirstAsync());

        var foreignPartial = await DoctorSession.PostAsync($"{Payments}/{foreignPaymentId}/partial-refund", new { amountEgp = 50m, reason = "خصم متأخر" });
        Assert.Equal(404, foreignPartial.StatusCode);
        Assert.Equal("NOT_FOUND", foreignPartial.Code);
        var foreignWhole = await DoctorSession.PostAsync($"{Payments}/{foreignPaymentId}/refund", new { reason = "خصم متأخر" });
        Assert.Equal(404, foreignWhole.StatusCode);
        Assert.Equal("NOT_FOUND", foreignWhole.Code);

        // Nothing moved on either payment.
        Assert.Equal(PaymentStatus.Paid, (await PaymentAsync(ownPaymentId)).Status);
        Assert.Equal(PaymentStatus.Paid, (await PaymentAsync(foreignPaymentId)).Status);
    }

    private static JsonElement Row(Resp response, Guid userId)
    {
        foreach (var row in response.Body.EnumerateArray())
        {
            if (row.GetProperty("userId").GetGuid() == userId)
            {
                return row.Clone();
            }
        }

        throw new Xunit.Sdk.XunitException("The patient is not in the balances list.");
    }
}
