using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 10 of the clinic requests: the doctor writes a staged treatment plan from the clinic's price list, and every line
// keeps the price it was quoted at. The installments that pay for it are a later PR.
public class TreatmentPlanTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Session Patient, Guid Id)> PatientWithVisitAsync()
    {
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        return (patient, patient.User!.Id);
    }

    private async Task<Guid> PriceAsync(string nameAr = "حشو", string nameEn = "Filling", decimal priceEgp = 350)
    {
        var created = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr, nameEn, priceEgp });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    private static string Plans(Guid userId) => $"/api/v1/dashboard/patients/{userId}/treatment-plans";

    [Fact]
    public async Task The_doctor_writes_a_staged_plan_and_every_line_is_priced_from_the_clinic_list()
    {
        Enable(FeatureKeys.DentalPlans);
        var filling = await PriceAsync(priceEgp: 350);
        var crown = await PriceAsync("تاج", "Crown", 2500);
        var (_, userId) = await PatientWithVisitAsync();

        var created = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة علاج الضروس",
            note = "على مرحلتين",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = filling, tooth = 36, quantity = 2, surfaces = "mod" }, new { procedureId = crown, tooth = 36 } } },
                new { title = "المرحلة الثانية", items = new object[] { new { procedureId = filling, tooth = 46 } } },
            },
        });

        Assert.Equal(201, created.StatusCode);
        Assert.Equal("Draft", created["status"].GetString());
        Assert.Equal(3550m, created["totalEgp"].GetDecimal());
        Assert.NotEqual(Guid.Empty, created["doctorId"].GetGuid());
        var stages = created["stages"].EnumerateArray().ToList();
        Assert.Equal(2, stages.Count);
        Assert.Equal("المرحلة الأولى", stages[0].GetProperty("title").GetString());
        Assert.Equal(3200m, stages[0].GetProperty("subtotalEgp").GetDecimal());
        Assert.Equal(350m, stages[1].GetProperty("subtotalEgp").GetDecimal());
        var first = stages[0].GetProperty("items").EnumerateArray().Single(i => i.GetProperty("nameEn").GetString() == "Filling");
        Assert.Equal("حشو", first.GetProperty("nameAr").GetString());
        Assert.Equal(350m, first.GetProperty("priceEgp").GetDecimal());
        Assert.Equal(700m, first.GetProperty("lineTotalEgp").GetDecimal());
        Assert.Equal("MOD", first.GetProperty("surfaces").GetString());
        Assert.Equal(36, first.GetProperty("tooth").GetInt32());

        // The plan is in the patient's list, and the doctor reads it back whole.
        var list = await DoctorSession.GetAsync(Plans(userId));
        Assert.Equal(200, list.StatusCode);
        Assert.Equal(3550m, Assert.Single(list.Body.EnumerateArray()).GetProperty("totalEgp").GetDecimal());
        var reloaded = await DoctorSession.GetAsync($"/api/v1/dashboard/treatment-plans/{created.Id}");
        Assert.Equal(3550m, reloaded["totalEgp"].GetDecimal());
    }

    // A plan is a quote: a later change to the price list never rewrites a line that was already written.
    [Fact]
    public async Task A_price_change_never_re_prices_a_line_already_written()
    {
        Enable(FeatureKeys.DentalPlans);
        var filling = await PriceAsync(priceEgp: 350);
        var crown = await PriceAsync("تاج", "Crown", 2500);
        var (_, userId) = await PatientWithVisitAsync();
        var plan = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = filling, tooth = 11 } } } },
        });
        Assert.Equal(201, plan.StatusCode);
        var stageId = plan["stages"][0].GetProperty("id").GetGuid();
        var itemId = plan["stages"][0].GetProperty("items")[0].GetProperty("id").GetGuid();

        var repriced = await ClinicAdmin.PutAsync($"/api/v1/dashboard/procedures/{filling}", new { priceEgp = 500 });
        Assert.Equal(200, repriced.StatusCode);

        var unchanged = await DoctorSession.GetAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}");
        Assert.Equal(350m, unchanged["stages"][0].GetProperty("items")[0].GetProperty("priceEgp").GetDecimal());

        // Editing the note keeps the quoted price; moving the line to another treatment takes that treatment's price.
        var note = await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/stages/{stageId}/items/{itemId}", new { note = "حشو عميق" });
        Assert.Equal(200, note.StatusCode);
        Assert.Equal(350m, note["stages"][0].GetProperty("items")[0].GetProperty("priceEgp").GetDecimal());

        var swapped = await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/stages/{stageId}/items/{itemId}", new { procedureId = crown, tooth = 11 });
        Assert.Equal(200, swapped.StatusCode);
        Assert.Equal(2500m, swapped["stages"][0].GetProperty("items")[0].GetProperty("priceEgp").GetDecimal());
        Assert.Equal(2500m, swapped["totalEgp"].GetDecimal());
    }

    [Fact]
    public async Task A_line_must_name_a_treatment_the_clinic_still_offers()
    {
        Enable(FeatureKeys.DentalPlans);
        var filling = await PriceAsync(priceEgp: 350);
        var (_, userId) = await PatientWithVisitAsync();

        var noProcedure = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { tooth = 11 } } } },
        });
        Assert.Equal(400, noProcedure.StatusCode);
        Assert.Equal("VALIDATION_FAILED", noProcedure.Code);

        var unknown = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = Guid.NewGuid(), tooth = 11 } } } },
        });
        Assert.Equal(400, unknown.StatusCode);

        // Another clinic's price list is not this clinic's.
        var otherClinic = await World.NewClinicAsync("Other");
        var otherAdmin = await World.LoginAsync(await World.NewStaffAsync(otherClinic, isAdmin: true));
        var elsewhere = await otherAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "خلع", nameEn = "Extraction", priceEgp = 400 });
        Assert.Equal(201, elsewhere.StatusCode);
        var foreign = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = elsewhere.Id, tooth = 11 } } } },
        });
        Assert.Equal(400, foreign.StatusCode);

        // A treatment the clinic took off the list cannot start a new line.
        Assert.Equal(200, (await ClinicAdmin.PutAsync($"/api/v1/dashboard/procedures/{filling}", new { isActive = false })).StatusCode);
        var retired = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = filling, tooth = 11 } } } },
        });
        Assert.Equal(400, retired.StatusCode);
    }

    // Writing a plan is the doctor's or the admin's work; the desk reads it and records the money, and never writes one.
    [Fact]
    public async Task The_writer_or_the_clinic_admin_changes_a_plan_and_another_doctor_only_reads_it()
    {
        Enable(FeatureKeys.DentalPlans);
        var filling = await PriceAsync();
        var (_, userId) = await PatientWithVisitAsync();
        var plan = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = filling, tooth = 11 } } } },
        });
        Assert.Equal(201, plan.StatusCode);

        var colleague = await World.NewDoctorAsync(Clinic, "Dr Colleague");
        var colleagueSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(colleague.UserId).AsTask()))!);
        Assert.True((await colleagueSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { title = "خطة تانية" })).StatusCode is 403 or 404);

        // The desk reads plans and records money against them, but writes none: a new plan and a change are both refused.
        Assert.Equal(403, (await Staff.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { title = "خطة العلاج" })).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync(Plans(userId), new { title = "خطة من الاستقبال" })).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync(Plans(userId))).StatusCode);

        // The clinic admin changes any plan, and the doctor who wrote it keeps changing his own.
        Assert.Equal(200, (await ClinicAdmin.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { note = "اتفقنا على مرحلتين" })).StatusCode);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { title = "خطة الضروس" })).StatusCode);

        var outsider = await World.NewPatientAsync();
        Assert.Equal(403, (await outsider.GetAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}")).StatusCode);
    }

    [Fact]
    public async Task Another_clinic_cannot_see_or_change_the_plan()
    {
        Enable(FeatureKeys.DentalPlans);
        var filling = await PriceAsync();
        var (_, userId) = await PatientWithVisitAsync();
        var plan = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = filling, tooth = 11 } } } },
        });
        Assert.Equal(201, plan.StatusCode);

        var stranger = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync("Other")));
        Assert.Equal(404, (await stranger.GetAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}")).StatusCode);
        Assert.Equal(404, (await stranger.GetAsync(Plans(userId))).StatusCode);
        // The desk of another clinic is refused by role before any lookup; a doctor there reaches the clinic check and gets a 404.
        Assert.True((await stranger.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { title = "خطة" })).StatusCode is 403 or 404);
        var strangerDoctor = await World.NewDoctorAsync(await World.NewClinicAsync("Other two"), "Dr Stranger");
        var strangerDoctorSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(strangerDoctor.UserId).AsTask()))!);
        Assert.Equal(404, (await strangerDoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { title = "خطة" })).StatusCode);
    }

    [Fact]
    public async Task The_switch_keeps_the_plan_off_until_the_clinic_turns_it_on()
    {
        var filling = await PriceAsync();
        var (_, userId) = await PatientWithVisitAsync();

        var refused = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = filling, tooth = 11 } } } },
        });
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
        Assert.Equal("dentalPlans", refused["feature"].GetString());
    }

    [Fact]
    public async Task A_plan_moves_from_draft_to_active_to_completed_and_never_back()
    {
        Enable(FeatureKeys.DentalPlans);
        var filling = await PriceAsync();
        var (_, userId) = await PatientWithVisitAsync();
        var plan = await DoctorSession.PostAsync(Plans(userId), new { title = "خطة" });
        Assert.Equal(201, plan.StatusCode);

        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);
        var completed = await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Completed" });
        Assert.Equal(200, completed.StatusCode);
        Assert.Equal("Completed", completed["status"].GetString());

        var back = await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" });
        Assert.Equal(409, back.StatusCode);
        Assert.Equal("INVALID_TRANSITION", back.Code);

        // A plan that is under way is cancelled, not deleted; a draft can be thrown away.
        Assert.Equal(422, (await DoctorSession.DeleteAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}")).StatusCode);
        var draft = await DoctorSession.PostAsync(Plans(userId), new { title = "مسودة" });
        Assert.Equal(204, (await DoctorSession.DeleteAsync($"/api/v1/dashboard/treatment-plans/{draft.Id}")).StatusCode);
        Assert.Equal(404, (await DoctorSession.GetAsync($"/api/v1/dashboard/treatment-plans/{draft.Id}")).StatusCode);
    }

    [Fact]
    public async Task Stages_and_lines_are_added_changed_and_removed_one_at_a_time()
    {
        Enable(FeatureKeys.DentalPlans);
        var filling = await PriceAsync();
        var crown = await PriceAsync("تاج", "Crown", 2500);
        var (_, userId) = await PatientWithVisitAsync();
        var plan = await DoctorSession.PostAsync(Plans(userId), new { title = "خطة" });
        Assert.Equal(201, plan.StatusCode);

        var withStage = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/stages", new { title = "المرحلة الأولى", items = new object[] { new { procedureId = filling, tooth = 36 } } });
        Assert.Equal(200, withStage.StatusCode);
        var stageId = withStage["stages"][0].GetProperty("id").GetGuid();
        Assert.Equal(350m, withStage["totalEgp"].GetDecimal());

        var withItem = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/stages/{stageId}/items", new { procedureId = crown, tooth = 36 });
        Assert.Equal(200, withItem.StatusCode);
        Assert.Equal(2850m, withItem["totalEgp"].GetDecimal());
        var crownItemId = withItem["stages"][0].GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("nameEn").GetString() == "Crown").GetProperty("id").GetGuid();

        var removedItem = await DoctorSession.DeleteAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/stages/{stageId}/items/{crownItemId}");
        Assert.Equal(200, removedItem.StatusCode);
        Assert.Equal(350m, removedItem["totalEgp"].GetDecimal());

        var renamed = await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/stages/{stageId}", new { title = "المرحلة الأولى والثانية" });
        Assert.Equal(200, renamed.StatusCode);
        Assert.Equal("المرحلة الأولى والثانية", renamed["stages"][0].GetProperty("title").GetString());

        var emptied = await DoctorSession.DeleteAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/stages/{stageId}");
        Assert.Equal(200, emptied.StatusCode);
        Assert.Equal(0m, emptied["totalEgp"].GetDecimal());
        Assert.Empty(emptied["stages"].EnumerateArray());
    }

    [Fact]
    public async Task A_family_members_plan_is_its_own_and_the_patient_must_be_known_to_the_clinic()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.FamilyAccounts);
        var filling = await PriceAsync();
        var (patient, userId) = await PatientWithVisitAsync();
        var omar = await NewMemberAsync(patient);

        var child = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة عمر",
            familyMemberId = omar.Id,
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = filling, tooth = 54 } } } },
        });
        Assert.Equal(201, child.StatusCode);
        Assert.Equal(omar.Id, child["familyMemberId"].GetGuid());
        Assert.Equal(0, (await DoctorSession.GetAsync(Plans(userId))).Body.GetArrayLength());

        var stranger = await World.NewPatientAsync();
        Assert.Equal(404, (await DoctorSession.GetAsync(Plans(stranger.User!.Id))).StatusCode);
        Assert.Equal(404, (await DoctorSession.PostAsync(Plans(stranger.User!.Id), new { title = "خطة" })).StatusCode);

        var notHisChild = await DoctorSession.PostAsync(Plans(userId), new { title = "خطة", familyMemberId = Guid.NewGuid() });
        Assert.Equal(400, notHisChild.StatusCode);
    }

    [Fact]
    public async Task Reading_and_changing_a_plan_is_written_in_the_medical_record_log()
    {
        Enable(FeatureKeys.DentalPlans);
        var filling = await PriceAsync();
        var (_, userId) = await PatientWithVisitAsync();
        var plan = await DoctorSession.PostAsync(Plans(userId), new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = filling, tooth = 11 } } } },
        });
        Assert.Equal(201, plan.StatusCode);
        await DoctorSession.GetAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}");

        var rows = await World.WithDbAsync(d => d.MedicalRecordAccesses.AsNoTracking()
            .Where(a => a.Resource == MedicalRecordResource.TreatmentPlan && a.ResourceId == plan.Id)
            .OrderBy(a => a.CreatedAt).ToListAsync());
        Assert.Contains(rows, r => r.Action == MedicalRecordAction.Created);
        Assert.Contains(rows, r => r.Action == MedicalRecordAction.Viewed);
        Assert.All(rows, r => Assert.Equal(userId, r.PatientUserId));
    }
}
