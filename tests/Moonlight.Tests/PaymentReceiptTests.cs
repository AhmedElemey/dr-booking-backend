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
    private const string DisclaimerAr = "هذا إيصال دفع وليس فاتورة ضريبية.";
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

        // What it was for is the visit, and nothing about the work done in it. The day is written the way a person reads
        // it - "29 Dec 2026" and «29 ديسمبر 2026» - never as an ISO stamp (29 Dec 2026, the owner's finding).
        var line = Assert.Single(receipt["for"].EnumerateArray().ToList());
        Assert.Matches(@"^visit on \d{1,2} [A-Z][a-z]{2} \d{4}$", line.GetProperty("en").GetString());
        Assert.Matches(@"^زيارة يوم \d{1,2} [^\s]+ \d{4}$", line.GetProperty("ar").GetString());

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
        // D8: a draft takes no payment through the API, and this test is about the receipt of a plan payment on a plan
        // that is still a draft (the balances screen carries no such patient), so the money is seeded.
        await World.WithDbAsync(async d =>
        {
            d.TreatmentPlanPayments.Add(new TreatmentPlanPayment
            {
                ClinicId = Clinic.Id,
                PlanId = plan.Id,
                InstallmentId = installmentId,
                AmountEgp = 400m,
                Method = PlanPaymentMethod.InstaPay,
                ReferenceNumber = "TRX-9911",
                PaidOn = DateOnly.FromDateTime(Now),
                RecordedByUserId = ClinicAdmin.User!.Id,
                CreatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });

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

    // A receipt says money was taken. A payment that is still pending has taken nothing, so it has no receipt: the desk
    // is told which condition it is, not that the address was wrong (Claude's review, Dec 23, 2026).
    [Fact]
    public async Task A_pending_payment_has_no_receipt()
    {
        Enable(FeatureKeys.PaymentReceipts);
        var (appointmentId, _, patientUserId) = await PaidVisitAsync();
        var pendingId = await World.WithDbAsync(async d =>
        {
            var payment = new Payment
            {
                ClinicId = Clinic.Id,
                AppointmentId = appointmentId,
                PatientUserId = patientUserId,
                AmountEgp = 300m,
                Method = PaymentMethod.Cash,
                Kind = PaymentKind.Full,
                Provider = "cash",
                Status = PaymentStatus.Pending,
                CreatedAt = Factory.Clock.UtcNow,
            };
            d.Payments.Add(payment);
            await d.SaveChangesAsync();
            return payment.Id;
        });

        var receipt = await Staff.GetAsync(Receipt(pendingId));
        Assert.Equal(409, receipt.StatusCode);
        Assert.Equal("RECEIPT_NOT_AVAILABLE", receipt.Code);
    }

    // A cancelled plan payment keeps its row for the history, but it took nothing, so it prints no receipt either.
    [Fact]
    public async Task A_cancelled_plan_payment_has_no_receipt()
    {
        Enable(FeatureKeys.PaymentReceipts, FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "حشو", nameEn = "Filling", priceEgp = 1200m });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var userId = patient.User!.Id;
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans", new
        {
            title = "خطة ملغاة",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 26, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        // D8: a draft takes no payment, so the plan is started before its money is recorded.
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);
        var split = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/installments/split", new { count = 2, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var installmentId = split["installments"][0].GetProperty("id").GetGuid();
        var paid = await Staff.PostAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/installments/{installmentId}/payments", new { amountEgp = 200m, method = "Cash" });
        Assert.Equal(200, paid.StatusCode);
        var paymentId = await World.WithDbAsync(d => d.TreatmentPlanPayments.AsNoTracking()
            .Where(p => p.PlanId == plan.Id)
            .Select(p => p.Id)
            .FirstAsync());

        // While it is recorded, the receipt answers.
        Assert.Equal(200, (await Staff.GetAsync(Receipt(paymentId))).StatusCode);

        var cancelled = await ClinicAdmin.PostAsync(
            $"/api/v1/dashboard/treatment-plans/{plan.Id}/installments/{installmentId}/payments/{paymentId}/cancel",
            new { reason = "الدفعة اتسجلت مرتين" });
        Assert.Equal(200, cancelled.StatusCode);

        var receipt = await Staff.GetAsync(Receipt(paymentId));
        Assert.Equal(409, receipt.StatusCode);
        Assert.Equal("RECEIPT_NOT_AVAILABLE", receipt.Code);
    }

    // The plan asked for this one by name: a receptionist with payments.view reads the receipt, and its remaining figure
    // is the balance the same receptionist reads on the payments screen - not the admin's figure, not a fresh sum.
    [Fact]
    public async Task A_receptionist_reads_the_same_remaining_their_own_screen_shows()
    {
        Enable(FeatureKeys.PaymentReceipts);
        var (_, paymentId, patientUserId) = await PaidVisitAsync();
        var phone = TestWorld.NewPhone();
        // The admin surface answers the console's scheme alone, so the receptionist is created by a console admin.
        var console = await World.ConsoleSessionAsync((await World.NewAdminAsync()).Phone);
        var created = await console.PostAsync($"/api/v1/admin/clinics/{Clinic.Id}/users", new { phone, fullName = "Receptionist", role = "ClinicStaff" });
        Assert.Equal(201, created.StatusCode);
        var receptionist = await World.LoginAsync(phone);

        var receipt = await receptionist.GetAsync(Receipt(paymentId));
        Assert.Equal(200, receipt.StatusCode);
        Assert.Equal("desk", receipt["kind"].GetString());
        Assert.Equal(await ScreenRemainingAsync(patientUserId, receptionist), receipt["remainingEgp"].GetDecimal());
    }

    // A doctor who is not the clinic admin reads only his own plans' payments, so another doctor's payment is not found
    // at all rather than refused by name (Claude's review, Dec 23, 2026).
    [Fact]
    public async Task A_doctor_asking_for_another_doctors_plan_payment_is_not_found()
    {
        Enable(FeatureKeys.PaymentReceipts, FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "خلع", nameEn = "Extraction", priceEgp = 800m });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var userId = patient.User!.Id;
        // The default doctor's plan, and money taken against it at the desk.
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/treatment-plans", new
        {
            title = "خطة الطبيب الأول",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 46, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        // D8: a draft takes no payment, so the plan is started before its money is recorded.
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);
        var split = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/installments/split", new { count = 2, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var installmentId = split["installments"][0].GetProperty("id").GetGuid();
        Assert.Equal(200, (await Staff.PostAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/installments/{installmentId}/payments", new { amountEgp = 100m, method = "Cash" })).StatusCode);
        var paymentId = await World.WithDbAsync(d => d.TreatmentPlanPayments.AsNoTracking()
            .Where(p => p.PlanId == plan.Id)
            .Select(p => p.Id)
            .FirstAsync());

        var other = await World.NewDoctorAsync(Clinic, "Dr Other");
        var otherSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(other.UserId).AsTask()))!);
        var refused = await otherSession.GetAsync(Receipt(paymentId));
        Assert.Equal(404, refused.StatusCode);

        // The payment's own doctor still reads it, so the 404 above is the scope and not a broken receipt.
        Assert.Equal(200, (await DoctorSession.GetAsync(Receipt(paymentId))).StatusCode);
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

    // The scope answers before the switch: another clinic's payment is not found whatever this clinic's paymentReceipts
    // switch says. Before this the switch was read from the attribute, so the answer was FEATURE_DISABLED and the
    // payment id was confirmed to a clinic that may not read it (the owner's finding on the test build, 29 Dec 2026).
    [Fact]
    public async Task Another_clinics_payment_is_not_found_before_the_switch_is_asked()
    {
        var (_, paymentId, _) = await PaidVisitAsync();
        var otherClinic = await World.NewClinicAsync("Another clinic");
        var otherStaff = await World.LoginAsync(await World.NewStaffAsync(otherClinic));

        // The switch is off for both clinics: the clinic that owns the payment is refused by the switch, and the other
        // clinic is refused by the scope, on the very same payment id.
        var own = await Staff.GetAsync(Receipt(paymentId));
        Assert.Equal(403, own.StatusCode);
        Assert.Equal("FEATURE_DISABLED", own.Code);

        var theirs = await otherStaff.GetAsync(Receipt(paymentId));
        Assert.Equal(404, theirs.StatusCode);
        Assert.Equal("NOT_FOUND", theirs.Code);
    }
}
