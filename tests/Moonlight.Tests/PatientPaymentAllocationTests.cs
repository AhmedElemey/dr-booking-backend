using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 9 of the clinic plan, the allocation Ahmed decided on Dec 19, 2026: the desk takes one amount and the clinic puts it
// against what the patient owes, oldest due first, unless reception names the visit or the installment it is collecting
// for; whatever is left over stays as the patient's credit. The split is written down on the payment.
public class PatientPaymentAllocationTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Session Patient, Guid UserId)> PatientAsync()
    {
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        return (patient, patient.User!.Id);
    }

    // A completed visit that carries the service price, on the day of its slot.
    private async Task<Guid> VisitAsync(Session patient, TimeSpan fromNow)
    {
        var slot = await SlotAsync(fromNow);
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        // The visit has to be over before the desk can complete it.
        Factory.Clock.Advance(slot.EndsAt.AddMinutes(5) - Now);
        var done = await Staff.PostAsync($"{Dash(booked.Id)}/complete");
        Assert.Equal(200, done.StatusCode);
        return booked.Id;
    }

    // One installment of a plan, due on a day of its own.
    private async Task<Guid> InstallmentAsync(Guid userId, decimal amount, DateOnly dueOn)
    {
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = amount });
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
        // D8: a draft takes no payment, so the plan is started before its money is recorded.
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);
        var split = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/treatment-plans/{plan.Id}/installments",
            new { installments = new object[] { new { amountEgp = amount, dueOn = dueOn.ToString("yyyy-MM-dd") } } });
        Assert.Equal(200, split.StatusCode);
        return split["installments"][0].GetProperty("id").GetGuid();
    }

    private Task<Resp> PayAsync(Guid userId, object body) =>
        ClinicAdmin.PostAsync($"/api/v1/dashboard/patients/{userId}/payments", body);

    private static List<(Guid? AppointmentId, Guid? InstallmentId, decimal Amount)> Allocations(Resp response) =>
        response.Body.GetProperty("allocations").EnumerateArray()
            .Select(a => (
                a.GetProperty("appointmentId").ValueKind == System.Text.Json.JsonValueKind.Null ? (Guid?)null : a.GetProperty("appointmentId").GetGuid(),
                a.GetProperty("installmentId").ValueKind == System.Text.Json.JsonValueKind.Null ? (Guid?)null : a.GetProperty("installmentId").GetGuid(),
                a.GetProperty("amountEgp").GetDecimal()))
            .ToList();

    [Fact]
    public async Task The_money_goes_to_the_oldest_charge_first_across_visits_and_installments()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (patient, userId) = await PatientAsync();
        var first = await VisitAsync(patient, TimeSpan.FromDays(2));
        // The installment is due between the two visits, so the two days decide the order.
        var installment = await InstallmentAsync(userId, 700m, ClinicTime.LocalDate(Now, Cairo).AddDays(7));
        var second = await VisitAsync(patient, TimeSpan.FromDays(12));

        var paid = await PayAsync(userId, new { amountEgp = 800m, method = "Cash" });

        Assert.Equal(201, paid.StatusCode);
        Assert.Equal(0m, paid["creditEgp"].GetDecimal());
        var split = Allocations(paid);
        // The visit two days out is the oldest, then the installment due in seven; the visit twelve days out waits.
        Assert.Equal(2, split.Count);
        Assert.Equal(first, split[0].AppointmentId);
        Assert.Equal(300m, split[0].Amount);
        Assert.Equal(installment, split[1].InstallmentId);
        Assert.Equal(500m, split[1].Amount);
    }

    [Fact]
    public async Task A_named_visit_is_paid_first_and_the_rest_carries_on_oldest_first()
    {
        var (patient, userId) = await PatientAsync();
        var first = await VisitAsync(patient, TimeSpan.FromDays(2));
        var second = await VisitAsync(patient, TimeSpan.FromDays(12));

        var paid = await PayAsync(userId, new { amountEgp = 500m, method = "InstaPay", transactionRef = "TRX-77", appointmentId = second });

        Assert.Equal(201, paid.StatusCode);
        var split = Allocations(paid);
        Assert.Equal(2, split.Count);
        Assert.Equal(second, split[0].AppointmentId);
        Assert.Equal(300m, split[0].Amount);
        Assert.Equal(first, split[1].AppointmentId);
        Assert.Equal(200m, split[1].Amount);
    }

    [Fact]
    public async Task A_named_installment_is_paid_first_and_the_rest_carries_on_oldest_first()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (patient, userId) = await PatientAsync();
        var visit = await VisitAsync(patient, TimeSpan.FromDays(2));
        var installment = await InstallmentAsync(userId, 700m, ClinicTime.LocalDate(Now, Cairo).AddDays(7));

        var paid = await PayAsync(userId, new { amountEgp = 900m, method = "Wallet", installmentId = installment });

        Assert.Equal(201, paid.StatusCode);
        var split = Allocations(paid);
        Assert.Equal(2, split.Count);
        Assert.Equal(installment, split[0].InstallmentId);
        Assert.Equal(700m, split[0].Amount);
        Assert.Equal(visit, split[1].AppointmentId);
        Assert.Equal(200m, split[1].Amount);
    }

    [Fact]
    public async Task A_desk_payment_that_covers_a_visit_stops_the_visit_being_collected_again()
    {
        var (patient, userId) = await PatientAsync();
        var visit = await VisitAsync(patient, TimeSpan.FromDays(2));

        var paid = await PayAsync(userId, new { amountEgp = 300m, method = "Cash" });
        Assert.Equal(201, paid.StatusCode);

        var again = await Staff.PostAsync($"{Dash(visit)}/mark-paid", new { method = "Cash" });

        // The visit is already paid out of the patient's payment: a second collection would take the money twice.
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("PAYMENT_NOT_ALLOWED", again.Code);
    }

    [Fact]
    public async Task A_patient_level_payment_shows_in_the_payments_list_and_can_be_refunded()
    {
        var (patient, userId) = await PatientAsync();
        await VisitAsync(patient, TimeSpan.FromDays(2));

        var paid = await PayAsync(userId, new { amountEgp = 1000m, method = "InstaPay", transactionRef = "TRX-91" });
        Assert.Equal(201, paid.StatusCode);

        var list = await ClinicAdmin.GetAsync("/api/v1/dashboard/payments");
        Assert.Equal(200, list.StatusCode);
        var row = Assert.Single(list.Body.EnumerateArray(), r => r.GetProperty("id").GetGuid() == paid.Id);
        Assert.Equal(userId, row.GetProperty("patient").GetProperty("id").GetGuid());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, row.GetProperty("appointmentId").ValueKind);
        Assert.Equal(1000m, row.GetProperty("amountEgp").GetDecimal());

        // Its method can be corrected, and it can be refunded, without a visit to be found through.
        var corrected = await ClinicAdmin.PostAsync($"/api/v1/dashboard/payments/{paid.Id}/method", new { method = "Cash", reason = "الاستقبال سجلها غلط" });
        Assert.Equal(200, corrected.StatusCode);
        Assert.Equal("Cash", corrected["method"].GetString());

        var refunded = await ClinicAdmin.PostAsync($"/api/v1/dashboard/payments/{paid.Id}/refund", new { reason = "دفعة مكررة" });
        Assert.Equal(200, refunded.StatusCode);
        Assert.Equal("Refunded", refunded["status"].GetString());
    }

    [Fact]
    public async Task An_allocation_to_an_installment_is_paid_money_on_the_plan()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (patient, userId) = await PatientAsync();
        await VisitAsync(patient, TimeSpan.FromDays(20));
        var installment = await InstallmentAsync(userId, 700m, ClinicTime.LocalDate(Now, Cairo).AddDays(5));

        var paid = await PayAsync(userId, new { amountEgp = 700m, method = "Cash", installmentId = installment });
        Assert.Equal(201, paid.StatusCode);

        // One ledger: the plan's own balance reads the desk payment as money paid on that installment.
        var balance = await ClinicAdmin.GetAsync($"/api/v1/dashboard/patients/{userId}/plan-balance");
        Assert.Equal(200, balance.StatusCode);
        var plan = Assert.Single(balance.Body.EnumerateArray());
        Assert.Equal(700m, plan.GetProperty("paidEgp").GetDecimal());
        Assert.Equal(0m, plan.GetProperty("remainingEgp").GetDecimal());
    }

    [Fact]
    public async Task Credit_left_by_an_earlier_payment_is_spent_by_the_next_due_and_shows_in_the_split()
    {
        var (patient, userId) = await PatientAsync();
        var first = await VisitAsync(patient, TimeSpan.FromDays(2));

        var paid = await PayAsync(userId, new { amountEgp = 1000m, method = "Cash" });
        Assert.Equal(201, paid.StatusCode);
        Assert.Equal(700m, paid["creditEgp"].GetDecimal());
        var creditPaymentId = paid.Id;

        // A new visit is a new charge; the money already held as credit is what pays it, not fresh money.
        var second = await VisitAsync(patient, TimeSpan.FromDays(6));
        var next = await PayAsync(userId, new { amountEgp = 50m, method = "Cash" });
        Assert.Equal(201, next.StatusCode);
        Assert.Equal(50m, next["creditEgp"].GetDecimal());

        var list = await ClinicAdmin.GetAsync("/api/v1/dashboard/payments");
        var row = Assert.Single(list.Body.EnumerateArray(), r => r.GetProperty("id").GetGuid() == creditPaymentId);
        var split = row.GetProperty("allocations").EnumerateArray()
            .Select(a => (Visit: a.GetProperty("appointmentId").GetGuid(), Amount: a.GetProperty("amountEgp").GetDecimal()))
            .ToList();
        Assert.Equal(2, split.Count);
        Assert.Contains(split, x => x.Visit == first && x.Amount == 300m);
        Assert.Contains(split, x => x.Visit == second && x.Amount == 300m);

        // The 1000 covered a 300 visit and left 700; the second visit takes 300 of that, so 400 stays as credit.
        Assert.Equal(400m, row.GetProperty("creditEgp").GetDecimal());
        var balances = await ClinicAdmin.GetAsync("/api/v1/dashboard/patients/balances");
        var balance = Assert.Single(balances.Body.EnumerateArray(), r => r.GetProperty("userId").GetGuid() == userId);
        Assert.Equal(600m, balance.GetProperty("totalEgp").GetDecimal());
        Assert.Equal(1050m, balance.GetProperty("paidEgp").GetDecimal());
    }

    [Fact]
    public async Task A_visit_covered_by_a_patient_payment_reads_as_paid_in_the_agenda()
    {
        var (patient, userId) = await PatientAsync();
        var visit = await VisitAsync(patient, TimeSpan.FromDays(2));

        var paid = await PayAsync(userId, new { amountEgp = 300m, method = "Cash" });
        Assert.Equal(201, paid.StatusCode);

        var agenda = await ClinicAdmin.GetAsync($"{Dash(visit)}");
        Assert.Equal(200, agenda.StatusCode);
        Assert.Equal("Paid", agenda["paymentStatus"].GetString());
    }

    [Fact]
    public async Task A_visit_that_is_not_this_patients_is_not_found()
    {
        var (patient, userId) = await PatientAsync();
        await VisitAsync(patient, TimeSpan.FromDays(2));
        var (other, otherUserId) = await PatientAsync();
        var otherVisit = await VisitAsync(other, TimeSpan.FromDays(2));

        var paid = await PayAsync(userId, new { amountEgp = 100m, method = "Cash", appointmentId = otherVisit });

        // Not a quiet fall back to oldest-first: the desk named somebody else's visit, so the patient's id is not found.
        Assert.Equal(404, paid.StatusCode);
        Assert.Empty(await World.WithDbAsync(d => d.Payments.AsNoTracking()
            .Where(x => x.PatientUserId == userId || x.PatientUserId == otherUserId).ToListAsync()));
    }

    [Fact]
    public async Task A_transfer_number_longer_than_sixty_characters_is_refused()
    {
        var (_, userId) = await PatientAsync();

        var paid = await PayAsync(userId, new { amountEgp = 100m, method = "InstaPay", transactionRef = new string('9', 61) });

        Assert.Equal(400, paid.StatusCode);
    }

    [Fact]
    public async Task What_is_left_over_every_charge_stays_as_the_patients_credit()
    {
        var (patient, userId) = await PatientAsync();
        var visit = await VisitAsync(patient, TimeSpan.FromDays(2));

        var paid = await PayAsync(userId, new { amountEgp = 1000m, method = "Cash" });

        Assert.Equal(201, paid.StatusCode);
        Assert.Equal(700m, paid["creditEgp"].GetDecimal());
        var split = Allocations(paid);
        Assert.Single(split);
        Assert.Equal(visit, split[0].AppointmentId);
        Assert.Equal(300m, split[0].Amount);

        // The balance reads the money once: 1000 paid against a 300 visit leaves the patient 700 in credit, not owing.
        var balances = await ClinicAdmin.GetAsync("/api/v1/dashboard/patients/balances");
        var row = Assert.Single(balances.Body.EnumerateArray(), r => r.GetProperty("userId").GetGuid() == userId);
        Assert.Equal(300m, row.GetProperty("totalEgp").GetDecimal());
        Assert.Equal(1000m, row.GetProperty("paidEgp").GetDecimal());
        Assert.Equal(-700m, row.GetProperty("remainingEgp").GetDecimal());
    }

    // B26: the amount column holds 99,999,999.99, and a bigger payment came back as a 500 that told the desk nothing.
    // The million is the owner's own limit on one payment, refused before anything is read or written, and the limit
    // itself still goes through.
    [Fact]
    public async Task A_payment_above_a_million_is_refused_before_the_database_sees_it()
    {
        var (patient, userId) = await PatientAsync();
        await VisitAsync(patient, TimeSpan.FromDays(2));

        var justOver = await PayAsync(userId, new { amountEgp = 1_000_001m, method = "Cash" });
        Assert.Equal(400, justOver.StatusCode);
        Assert.Equal("PAYMENT_AMOUNT_TOO_LARGE", justOver.Code);

        var absurd = await PayAsync(userId, new { amountEgp = 999_999_999_999m, method = "Cash" });
        Assert.Equal(400, absurd.StatusCode);
        Assert.Equal("PAYMENT_AMOUNT_TOO_LARGE", absurd.Code);

        // A million exactly is a payment the desk can take.
        var atTheCap = await PayAsync(userId, new { amountEgp = 1_000_000m, method = "Cash" });
        Assert.Equal(201, atTheCap.StatusCode);
    }
}
