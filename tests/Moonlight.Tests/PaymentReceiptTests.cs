using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The receipt a patient takes away (F5, Dec 22, 2026): one endpoint answers everything it prints, in both languages, so
// the print and any later app view cannot disagree with each other or with the payments screen. It reads the desk
// payments and the treatment-plan payments, two separate tables, through the one DTO.
public class PaymentReceiptTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Payments = "/api/v1/dashboard/payments";
    private const string DisclaimerAr = "هذا إيصال استلام نقدية وليس فاتورة ضريبية.";
    private const string DisclaimerEn = "This is a payment receipt, not a tax invoice.";

    private static string Receipt(Guid paymentId) => $"{Payments}/{paymentId}/receipt";

    // A visit the desk collected for, and the payment row it wrote.
    private async Task<(Guid AppointmentId, Guid PaymentId, Guid PatientUserId)> PaidVisitAsync()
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
        return (booked.Id, paymentId, patient.User!.Id);
    }

    // The figure the payments screen shows this caller for one patient, which the receipt must never disagree with.
    private async Task<decimal> ScreenRemainingAsync(Guid patientUserId, Session? session = null)
    {
        var rows = await (session ?? Staff).GetAsync("/api/v1/dashboard/patients/balances");
        Assert.Equal(200, rows.StatusCode);
        var row = rows.Body.EnumerateArray().FirstOrDefault(r => r.GetProperty("userId").GetGuid() == patientUserId);
        Assert.True(row.ValueKind == JsonValueKind.Object, "the patient is not on the caller's balances screen");
        return row.GetProperty("remainingEgp").GetDecimal();
    }

    [Fact]
    public async Task The_receipt_agrees_with_the_payments_screen()
    {
        Enable(FeatureKeys.PaymentReceipts);
        var (_, paymentId, patientUserId) = await PaidVisitAsync();

        var receipt = await Staff.GetAsync(Receipt(paymentId));
        Assert.Equal(200, receipt.StatusCode);
        Assert.Equal(paymentId, receipt["paymentId"].GetGuid());
        Assert.Equal("desk", receipt["kind"].GetString());
        Assert.Equal("Paid", receipt["status"].GetString());
        Assert.Equal(300m, receipt["amountEgp"].GetDecimal());
        Assert.Equal("Cash", receipt["method"].GetString());
        Assert.Equal(Clinic.NameAr, receipt["clinicNameAr"].GetString());
        Assert.Equal(Clinic.NameEn, receipt["clinicNameEn"].GetString());
        Assert.Equal(Clinic.AddressAr, receipt["clinicAddressAr"].GetString());
        Assert.Equal(Clinic.Phone, receipt["clinicPhone"].GetString());
        Assert.Equal(DisclaimerAr, receipt["disclaimerAr"].GetString());
        Assert.Equal(DisclaimerEn, receipt["disclaimerEn"].GetString());

        // The payment's own short id, never a running number that would read as a document number.
        Assert.Equal(paymentId.ToString("N")[..8].ToUpperInvariant(), receipt["receiptId"].GetString());

        // What it was for is the visit, and nothing about the work done in it.
        var line = Assert.Single(receipt["for"].EnumerateArray().ToList());
        Assert.StartsWith("visit on ", line.GetProperty("en").GetString());
        Assert.StartsWith("زيارة يوم ", line.GetProperty("ar").GetString());

        // The remaining is the balance the same caller reads on the payments screen, to the piaster.
        Assert.Equal(await ScreenRemainingAsync(patientUserId), receipt["remainingEgp"].GetDecimal());

        // Nothing has gone back, so neither of those two figures is printed.
        Assert.Equal(JsonValueKind.Null, receipt.Body.GetProperty("refundedEgp").ValueKind);
        Assert.Equal(JsonValueKind.Null, receipt.Body.GetProperty("netPaidEgp").ValueKind);
    }

    [Fact]
    public async Task A_part_of_the_payment_given_back_prints_the_refunded_figure_and_the_net_paid()
    {
        Enable(FeatureKeys.PaymentReceipts, FeatureKeys.PartialRefund);
        var (appointmentId, paymentId, patientUserId) = await PaidVisitAsync();
        var refund = await ClinicAdmin.PostAsync($"{Payments}/{paymentId}/partial-refund", new { amountEgp = 100m, reason = "خصم متأخر", appointmentId });
        Assert.Equal(200, refund.StatusCode);

        var receipt = await Staff.GetAsync(Receipt(paymentId));
        Assert.Equal(200, receipt.StatusCode);
        Assert.Equal(300m, receipt["amountEgp"].GetDecimal());
        Assert.Equal(100m, receipt["refundedEgp"].GetDecimal());
        Assert.Equal(200m, receipt["netPaidEgp"].GetDecimal());
        Assert.Equal("Paid", receipt["status"].GetString());
        // The money that went back is no longer held, so the remaining follows the same refund the screen counts.
        Assert.Equal(await ScreenRemainingAsync(patientUserId), receipt["remainingEgp"].GetDecimal());
    }

    [Fact]
    public async Task A_plan_installment_payment_has_its_own_receipt()
    {
        Enable(FeatureKeys.PaymentReceipts, FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = 3000m });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        Assert.Equal(200, (await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" })).StatusCode);
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var userId = patient.User!.Id;
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        var split = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/installments/split", new { count = 3, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var installmentId = split["installments"][0].GetProperty("id").GetGuid();
        var paid = await Staff.PostAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/installments/{installmentId}/payments", new { amountEgp = 400m, method = "InstaPay", referenceNumber = "TRX-9911" });
        Assert.Equal(200, paid.StatusCode);

        var paymentId = await World.WithDbAsync(d => d.TreatmentPlanPayments.AsNoTracking()
            .Where(p => p.PlanId == plan.Id)
            .Select(p => p.Id)
            .FirstAsync());
        var receipt = await Staff.GetAsync(Receipt(paymentId));
        Assert.Equal(200, receipt.StatusCode);
        Assert.Equal("plan", receipt["kind"].GetString());
        Assert.Equal("Recorded", receipt["status"].GetString());
        Assert.Equal(400m, receipt["amountEgp"].GetDecimal());
        Assert.Equal("InstaPay", receipt["method"].GetString());
        Assert.Equal("Hala Samir", receipt["patientName"].GetString());
        // The plan and its installment, never the procedure or the tooth.
        var line = Assert.Single(receipt["for"].EnumerateArray().ToList());
        Assert.Equal("plan: خطة علاج, installment 1", line.GetProperty("en").GetString());
        Assert.Equal("خطة: خطة علاج، القسط 1", line.GetProperty("ar").GetString());
        // A draft plan is not a charge yet, so the balances screen does not carry this patient at all - and the receipt
        // prints no remaining line, which is the same rule from the other side: it never shows a figure the screen hides.
        var balances = await Staff.GetAsync("/api/v1/dashboard/patients/balances");
        Assert.DoesNotContain(balances.Body.EnumerateArray().ToList(), r => r.GetProperty("userId").GetGuid() == userId);
        Assert.Equal(JsonValueKind.Null, receipt.Body.GetProperty("remainingEgp").ValueKind);
    }

    [Fact]
    public async Task The_switch_off_is_403()
    {
        var (_, paymentId, _) = await PaidVisitAsync();

        var receipt = await Staff.GetAsync(Receipt(paymentId));
        Assert.Equal(403, receipt.StatusCode);
        Assert.Equal("FEATURE_DISABLED", receipt.Code);
    }

    [Fact]
    public async Task A_payment_that_is_not_the_callers_is_not_found()
    {
        Enable(FeatureKeys.PaymentReceipts);

        var receipt = await Staff.GetAsync(Receipt(Guid.NewGuid()));
        Assert.Equal(404, receipt.StatusCode);
    }
}
