using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Records;

namespace Moonlight.Tests;

public class ChartTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Session Patient, Guid Id)> PatientWithVisitAsync()
    {
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        return (patient, patient.User!.Id);
    }

    [Theory]
    [InlineData(11, true)]
    [InlineData(18, true)]
    [InlineData(19, false)]
    [InlineData(28, true)]
    [InlineData(48, true)]
    [InlineData(49, false)]
    [InlineData(51, true)]
    [InlineData(55, true)]
    [InlineData(56, false)]
    [InlineData(85, true)]
    [InlineData(86, false)]
    [InlineData(10, false)]
    [InlineData(90, false)]
    [InlineData(0, false)]
    public void Fdi_numbers_are_validated(int tooth, bool valid) => Assert.Equal(valid, ChartService.IsValidTooth(tooth));

    [Fact]
    public async Task Chart_entries_are_created_listed_edited_and_deleted()
    {
        Enable(FeatureKeys.PatientRecords);
        var (_, userId) = await PatientWithVisitAsync();
        Assert.Empty((await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}/chart"))["entries"].EnumerateArray());

        var caries = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 36, surfaces = "dom", condition = "Caries", note = "deep" });
        Assert.Equal(201, caries.StatusCode);
        Assert.Equal("MOD", caries["surfaces"].GetString());
        Assert.Equal("Planned", caries["status"].GetString());
        Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var whole = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 11, condition = "Crown", status = "Done" });
        Assert.Equal(201, whole.StatusCode);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, whole.Body.GetProperty("surfaces").ValueKind);

        var chart = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}/chart");
        Assert.Equal(2, chart["entries"].GetArrayLength());
        Assert.Equal(11, chart["entries"][0].GetProperty("tooth").GetInt32());

        var updated = await DoctorSession.PutAsync($"/api/v1/dashboard/chart/{caries.Id}", new { tooth = 36, surfaces = "OD", condition = "Filling", status = "Done" });
        Assert.Equal(200, updated.StatusCode);
        Assert.Equal("OD", updated["surfaces"].GetString());
        Assert.Equal("Filling", updated["condition"].GetString());

        Assert.Equal(204, (await DoctorSession.DeleteAsync($"/api/v1/dashboard/chart/{whole.Id}")).StatusCode);
        Assert.Equal(1, (await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}/chart"))["entries"].GetArrayLength());
    }

    [Fact]
    public async Task Invalid_input_is_rejected()
    {
        Enable(FeatureKeys.PatientRecords);
        var (_, userId) = await PatientWithVisitAsync();
        var url = $"/api/v1/dashboard/patients/{userId}/chart";
        Assert.Equal(400, (await DoctorSession.PostAsync(url, new { tooth = 19, condition = "Caries" })).StatusCode);
        Assert.Equal(400, (await DoctorSession.PostAsync(url, new { condition = "Caries" })).StatusCode);
        Assert.Equal(400, (await DoctorSession.PostAsync(url, new { tooth = 11 })).StatusCode);
        Assert.Equal(400, (await DoctorSession.PostAsync(url, new { tooth = 11, condition = "Caries", surfaces = "MX" })).StatusCode);
        Assert.Equal(400, (await DoctorSession.PostAsync(url, new { tooth = 11, condition = "Caries", surfaces = "MM" })).StatusCode);
        Assert.Equal(400, (await DoctorSession.PostAsync(url, new { tooth = 11, condition = "Nope" })).StatusCode);
    }

    [Fact]
    public async Task Child_teeth_and_family_member_charts_are_separate()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.FamilyAccounts);
        var (patient, userId) = await PatientWithVisitAsync();
        var omar = await NewMemberAsync(patient);

        Assert.Equal(201, (await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { familyMemberId = omar.Id, tooth = 54, condition = "Sealant" })).StatusCode);
        Assert.Equal(201, (await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 24, condition = "Filling" })).StatusCode);

        var own = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}/chart");
        Assert.Equal(24, Assert.Single(own["entries"].EnumerateArray()).GetProperty("tooth").GetInt32());
        var child = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}/chart?familyMemberId={omar.Id}");
        Assert.Equal(54, Assert.Single(child["entries"].EnumerateArray()).GetProperty("tooth").GetInt32());
        Assert.Equal(400, (await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { familyMemberId = Guid.NewGuid(), tooth = 11, condition = "Caries" })).StatusCode);
    }

    [Fact]
    public async Task Scope_other_clinics_and_non_authors_cannot_change_entries()
    {
        Enable(FeatureKeys.PatientRecords);
        var (patient, userId) = await PatientWithVisitAsync();
        var stranger = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync("Other")));
        Assert.Equal(404, (await stranger.GetAsync($"/api/v1/dashboard/patients/{userId}/chart")).StatusCode);
        // Recording a tooth is the doctor's work (Ahmed, Dec 21, 2026), so the desk of the other clinic is refused by the
        // permission before the scope is asked - the same order the record-entry routes already follow.
        Assert.Equal(403, (await stranger.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 11, condition = "Caries" })).StatusCode);

        var byDoctor = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 46, condition = "RootCanal", status = "InProgress" });
        Assert.Equal(201, byDoctor.StatusCode);
        Assert.NotEqual(Guid.Empty, byDoctor["doctorId"].GetGuid());
        Assert.Equal(403, (await stranger.PutAsync($"/api/v1/dashboard/chart/{byDoctor.Id}", new { tooth = 46, condition = "Crown" })).StatusCode);
        Assert.Equal(403, (await stranger.DeleteAsync($"/api/v1/dashboard/chart/{byDoctor.Id}")).StatusCode);

        var colleague = await World.NewDoctorAsync(Clinic, "Dr Colleague");
        var colleagueSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(colleague.UserId).AsTask()))!);
        Assert.True((await colleagueSession.PutAsync($"/api/v1/dashboard/chart/{byDoctor.Id}", new { tooth = 46, condition = "Crown" })).StatusCode is 403 or 404);
        // Recording teeth is the doctor's work (Ahmed, Dec 21, 2026): the desk no longer edits another doctor's entry,
        // it only reads the chart.
        Assert.Equal(403, (await Staff.PutAsync($"/api/v1/dashboard/chart/{byDoctor.Id}", new { tooth = 46, condition = "Crown" })).StatusCode);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/chart/{byDoctor.Id}", new { tooth = 46, condition = "RootCanal", status = "Done" })).StatusCode);
        Assert.Equal(403, (await patient.GetAsync($"/api/v1/dashboard/patients/{userId}/chart")).StatusCode);
    }
}
