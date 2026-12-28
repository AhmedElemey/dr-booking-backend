using System.Text.Json;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Tests;

// The installment tab of the payments screen (Ahmed, Dec 28, 2026): the money the desk took against treatment-plan
// installments, read across plans instead of one plan at a time, so a day can be closed and a figure handed to the
// accountant. It is the same money the plan screens carry, it keeps the day it was taken on, and it stays readable after
// the dental switches go off - the history is the only place that old money can still be seen.
public class PlanPaymentListTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private const string Tab = "/api/v1/dashboard/payments/plan";

    private static string Installments(Guid planId) => $"/api/v1/dashboard/treatment-plans/{planId}/installments";

    private static string PlanPath(Guid planId) => $"/api/v1/dashboard/treatment-plans/{planId}";

    // A started plan for one patient, split into its installments, made by the doctor who owns it.
    private async Task<(Guid PlanId, Guid[] InstallmentIds)> PlanAsync(
        Session admin,
        Session doctor,
        Guid patientUserId,
        int count = 1,
        decimal price = 3000m)
    {
        var procedure = await admin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = price });
        Assert.Equal(201, procedure.StatusCode);
        var plan = await doctor.PostAsync($"/api/v1/dashboard/patients/{patientUserId}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        var planId = plan.Id;
        var split = await doctor.PostAsync($"{Installments(planId)}/split", new { count, everyDays = 30, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var installmentIds = split["installments"].EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToArray();
        Assert.Equal(count, installmentIds.Length);
        // D8: a draft plan takes no payment, and this tab is about money that was taken.
        Assert.Equal(200, (await doctor.PutAsync(PlanPath(planId), new { status = "Active" })).StatusCode);
        return (planId, installmentIds);
    }

    // The desk takes money against one installment and answers with the row it wrote.
    private async Task<Guid> PayAsync(
        Session desk,
        Guid planId,
        Guid installmentId,
        decimal amount,
        string paidOn,
        string method = "Cash",
        string? reference = null)
    {
        var paid = await desk.PostAsync($"{Installments(planId)}/{installmentId}/payments", new
        {
            amountEgp = amount,
            method,
            referenceNumber = reference,
            paidOn,
        });
        Assert.Equal(200, paid.StatusCode);
        var payment = paid["installments"].EnumerateArray()
            .SelectMany(i => i.GetProperty("payments").EnumerateArray())
            .Last(p => p.GetProperty("status").GetString() == "Recorded");
        return payment.GetProperty("id").GetGuid();
    }

    private async Task<(Guid UserId, Session Patient)> PatientAsync(string name, Doctor? doctor = null)
    {
        var patient = await World.NewPatientAsync();
        Assert.Equal(200, (await patient.PutAsync("/api/v1/me", new { fullName = name })).StatusCode);
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2), doctor));
        return (patient.User!.Id, patient);
    }

    private static List<JsonElement> Rows(Resp response)
    {
        Assert.Equal(200, response.StatusCode);
        return response.Body.EnumerateArray().ToList();
    }

    [Fact]
    public async Task The_tab_lists_the_money_taken_against_plan_installments()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (userId, _) = await PatientAsync("Hala Samir");
        var (planId, installmentIds) = await PlanAsync(ClinicAdmin, DoctorSession, userId, price: 3000m);
        var paymentId = await PayAsync(ClinicAdmin, planId, installmentIds[0], 3000m, "2026-12-20", "InstaPay", "TRX-9911");

        var row = Assert.Single(Rows(await ClinicAdmin.GetAsync(Tab, "en")));

        Assert.Equal(paymentId, row.GetProperty("id").GetGuid());
        Assert.Equal(planId, row.GetProperty("planId").GetGuid());
        Assert.Equal("خطة علاج", row.GetProperty("planTitle").GetString());
        Assert.Equal(installmentIds[0], row.GetProperty("installmentId").GetGuid());
        Assert.Equal(1, row.GetProperty("installmentNumber").GetInt32());
        Assert.Equal(userId, row.GetProperty("patientId").GetGuid());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("familyMemberId").ValueKind);
        Assert.Equal("Hala Samir", row.GetProperty("patientName").GetString());
        Assert.Equal(Doctor.Id, row.GetProperty("doctor").GetProperty("id").GetGuid());
        Assert.Equal(Doctor.NameEn, row.GetProperty("doctor").GetProperty("name").GetString());
        Assert.Equal(3000m, row.GetProperty("amountEgp").GetDecimal());
        Assert.Equal("InstaPay", row.GetProperty("method").GetString());
        Assert.Equal("TRX-9911", row.GetProperty("referenceNumber").GetString());
        Assert.Equal("2026-12-20", row.GetProperty("paidOn").GetString());
        Assert.Equal("Recorded", row.GetProperty("status").GetString());
    }

    // The tab is closed by day, on the day the money was taken - not the day the row was typed.
    [Fact]
    public async Task The_newest_day_comes_first_and_the_range_keeps_the_days_inside_it()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (userId, _) = await PatientAsync("Hala Samir");
        var (planId, installmentIds) = await PlanAsync(ClinicAdmin, DoctorSession, userId, count: 2, price: 3000m);
        await PayAsync(ClinicAdmin, planId, installmentIds[0], 1500m, "2026-12-18");
        await PayAsync(ClinicAdmin, planId, installmentIds[1], 1500m, "2026-12-20");

        var all = Rows(await ClinicAdmin.GetAsync(Tab));
        Assert.Equal(new[] { "2026-12-20", "2026-12-18" }, all.Select(r => r.GetProperty("paidOn").GetString()).ToArray());

        var from = Assert.Single(Rows(await ClinicAdmin.GetAsync($"{Tab}?from=2026-12-20")));
        Assert.Equal("2026-12-20", from.GetProperty("paidOn").GetString());

        var to = Assert.Single(Rows(await ClinicAdmin.GetAsync($"{Tab}?to=2026-12-18")));
        Assert.Equal("2026-12-18", to.GetProperty("paidOn").GetString());

        var between = Rows(await ClinicAdmin.GetAsync($"{Tab}?from=2026-12-18&to=2026-12-19"));
        Assert.Equal("2026-12-18", Assert.Single(between).GetProperty("paidOn").GetString());
    }

    // A cancelled payment gave the money back, but the row is the record of it: the tab keeps it, marked cancelled.
    [Fact]
    public async Task A_cancelled_payment_keeps_its_row_on_the_tab()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (userId, _) = await PatientAsync("Hala Samir");
        var (planId, installmentIds) = await PlanAsync(ClinicAdmin, DoctorSession, userId);
        var paymentId = await PayAsync(ClinicAdmin, planId, installmentIds[0], 500m, "2026-12-20");
        var cancelled = await ClinicAdmin.PostAsync(
            $"{Installments(planId)}/{installmentIds[0]}/payments/{paymentId}/cancel",
            new { reason = "اتحسبت مرتين" });
        Assert.Equal(200, cancelled.StatusCode);

        var row = Assert.Single(Rows(await ClinicAdmin.GetAsync(Tab)));
        Assert.Equal(paymentId, row.GetProperty("id").GetGuid());
        Assert.Equal("Cancelled", row.GetProperty("status").GetString());
    }

    // A doctor who is not the clinic admin reads his own plans only, and the admin narrows the tab to one doctor.
    [Fact]
    public async Task A_doctor_reads_only_the_plans_of_his_own()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var otherDoctor = await World.NewDoctorAsync(Clinic, "Dr Other");
        var otherDoctorSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(otherDoctor.UserId).AsTask()))!);

        var (minePatient, _) = await PatientAsync("Hala Samir");
        var (theirsPatient, _) = await PatientAsync("Omar Fathy", otherDoctor);
        var (myPlan, myInstallments) = await PlanAsync(ClinicAdmin, DoctorSession, minePatient);
        var (theirPlan, theirInstallments) = await PlanAsync(ClinicAdmin, otherDoctorSession, theirsPatient);
        var myPayment = await PayAsync(ClinicAdmin, myPlan, myInstallments[0], 3000m, "2026-12-20");
        var theirPayment = await PayAsync(ClinicAdmin, theirPlan, theirInstallments[0], 3000m, "2026-12-20");

        Assert.Equal(myPayment, Assert.Single(Rows(await DoctorSession.GetAsync(Tab))).GetProperty("id").GetGuid());
        Assert.Equal(theirPayment, Assert.Single(Rows(await otherDoctorSession.GetAsync(Tab))).GetProperty("id").GetGuid());

        var clinicWide = Rows(await ClinicAdmin.GetAsync(Tab));
        Assert.Equal(2, clinicWide.Count);

        var narrowed = Assert.Single(Rows(await ClinicAdmin.GetAsync($"{Tab}?doctorId={otherDoctor.Id}")));
        Assert.Equal(theirPayment, narrowed.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Another_clinics_money_is_not_on_the_tab()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var otherClinic = await World.NewClinicAsync("Other Clinic");
        var otherAdmin = await World.LoginAsync(await World.NewStaffAsync(otherClinic, isAdmin: true));
        var otherDoctor = await World.NewDoctorAsync(otherClinic, "Dr Elsewhere");
        var otherDoctorSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(otherDoctor.UserId).AsTask()))!);
        var (otherPatient, _) = await PatientAsync("Sara Adel", otherDoctor);
        var (otherPlan, otherInstallments) = await PlanAsync(otherAdmin, otherDoctorSession, otherPatient);
        var theirPayment = await PayAsync(otherAdmin, otherPlan, otherInstallments[0], 3000m, "2026-12-20");

        var (myPatient, _) = await PatientAsync("Hala Samir");
        var (myPlan, myInstallments) = await PlanAsync(ClinicAdmin, DoctorSession, myPatient);
        var myPayment = await PayAsync(ClinicAdmin, myPlan, myInstallments[0], 3000m, "2026-12-20");

        var mine = Assert.Single(Rows(await ClinicAdmin.GetAsync(Tab)));
        Assert.Equal(myPayment, mine.GetProperty("id").GetGuid());
        Assert.NotEqual(theirPayment, mine.GetProperty("id").GetGuid());

        var theirs = Assert.Single(Rows(await otherAdmin.GetAsync(Tab)));
        Assert.Equal(theirPayment, theirs.GetProperty("id").GetGuid());
    }

    // A clinic that stopped selling plans still reads the money it took: the history is not behind the switches.
    [Fact]
    public async Task The_tab_is_readable_after_the_dental_switches_go_off()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (userId, _) = await PatientAsync("Hala Samir");
        var (planId, installmentIds) = await PlanAsync(ClinicAdmin, DoctorSession, userId);
        var paymentId = await PayAsync(ClinicAdmin, planId, installmentIds[0], 3000m, "2026-12-20");

        Disable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);

        var row = Assert.Single(Rows(await ClinicAdmin.GetAsync(Tab)));
        Assert.Equal(paymentId, row.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task A_caller_without_the_payments_permission_is_refused()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments, FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await Staff.GetAsync(Tab)).StatusCode);

        var set = await ClinicAdmin.PutAsync("/api/v1/dashboard/permissions/roles/ClinicStaff", new
        {
            permissions = new Dictionary<string, bool> { [PermissionKeys.PaymentsView] = false },
        });
        Assert.Equal(200, set.StatusCode);

        Assert.Equal(403, (await Staff.GetAsync(Tab)).StatusCode);
    }
}
