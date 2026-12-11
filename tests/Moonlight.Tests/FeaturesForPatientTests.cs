using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A patient's switches are the ones the clinic that last saw them has: a
// patient's token carries no clinic, and the deployment value would hide a
// switch their own clinic turned on.
public class FeaturesForPatientTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task OverrideAsync(Clinic clinic, string key, bool value)
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());
        var response = await admin.PutAsync($"/api/v1/admin/clinics/{clinic.Id}/features", new
        {
            features = new Dictionary<string, bool?> { [key] = value },
        });
        Assert.Equal(200, response.StatusCode);
    }

    private async Task<Session> PatientAsync()
    {
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        return patient;
    }

    private static bool PatientRecordsOn(Resp body) =>
        body["features"].GetProperty(FeatureKeys.PatientRecords).GetBoolean();

    [Fact]
    public async Task A_patient_gets_the_switches_of_the_clinic_that_saw_them()
    {
        await OverrideAsync(Clinic, FeatureKeys.PatientRecords, true);
        var patient = await PatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));

        var body = await patient.GetAsync("/api/v1/features");

        Assert.True(PatientRecordsOn(body));
        Assert.Equal(FeatureSources.Override, body["source"].GetString());
    }

    // The other half of the rule above: when the clinic that answers for the patient keeps patient records off, the
    // screen stays shut. Without this the empty-list change would have removed the only proof of the refusal.
    [Fact]
    public async Task A_patient_whose_clinic_keeps_patient_records_off_is_refused()
    {
        await OverrideAsync(Clinic, FeatureKeys.PatientRecords, false);
        var patient = await PatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(1)));

        var response = await patient.Client.GetAsync("/api/v1/me/records");

        Assert.Equal(403, (int)response.StatusCode);
        Assert.Equal("FEATURE_DISABLED", (await patient.GetAsync("/api/v1/me/records")).Code);
    }

    // Found on the deployed test build: a patient who had never been seen opened /me/records and got 403
    // FEATURE_DISABLED, because there was no clinic to ask and the deployment value is off. They have nothing to show,
    // so the screen owes them an empty list: the switches must not hide a screen they can only fill in later.
    [Fact]
    public async Task A_patient_who_has_never_been_seen_gets_an_empty_records_list_not_a_refusal()
    {
        var patient = await PatientAsync();

        var response = await patient.Client.GetAsync("/api/v1/me/records");

        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(0, (await patient.GetAsync("/api/v1/me/records"))["entries"].GetArrayLength());
    }

    // Found on the deployed test build: a patient whose only record is one the clinic kept to itself, and whose visit
    // kept no slot, opened /me/records and got 403 FEATURE_DISABLED. The empty answer asked for a visit, found none and
    // answered with the deployment value (off), while the clinic that wrote the record keeps patient records on. An
    // empty list is the honest answer, not a refusal.
    [Fact]
    public async Task A_patient_with_a_record_kept_from_them_is_not_refused_by_the_deployment_value()
    {
        await OverrideAsync(Clinic, FeatureKeys.PatientRecords, true);
        var patient = await PatientAsync();
        await World.WithDbAsync(async db =>
        {
            var now = Factory.Clock.UtcNow;
            db.PatientRecordEntries.Add(new PatientRecordEntry
            {
                PatientUserId = patient.User!.Id,
                ClinicId = Clinic.Id,
                AuthorUserId = patient.User!.Id,
                Kind = RecordKind.Note,
                Title = "Clinic note",
                VisibleToPatient = false,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
            return 0;
        });

        var response = await patient.Client.GetAsync("/api/v1/me/records");

        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(0, (await patient.GetAsync("/api/v1/me/records"))["entries"].GetArrayLength());
    }

    [Fact]
    public async Task A_patient_with_no_visit_gets_the_deployment_switches()
    {
        await OverrideAsync(Clinic, FeatureKeys.PatientRecords, true);
        var patient = await PatientAsync();

        var body = await patient.GetAsync("/api/v1/features");

        Assert.False(PatientRecordsOn(body));
        Assert.Equal(FeatureSources.Defaults, body["source"].GetString());
    }

    // Found on the deployed test build: a patient whose completed visit left no
    // slot behind looked like a patient with no visit at all, so the switches
    // answered with the deployment value while /me/records served the entries
    // that same clinic had shared. The mobile app gates the records row on the
    // switch, so the patient could not reach records the API was giving them.
    [Fact]
    public async Task A_patient_with_no_visit_left_gets_the_clinic_that_wrote_their_record()
    {
        await OverrideAsync(Clinic, FeatureKeys.PatientRecords, true);
        var patient = await PatientAsync();
        await World.WithDbAsync(async db =>
        {
            var now = Factory.Clock.UtcNow;
            db.PatientRecordEntries.Add(new PatientRecordEntry
            {
                PatientUserId = patient.User!.Id,
                ClinicId = Clinic.Id,
                AuthorUserId = patient.User!.Id,
                Kind = RecordKind.Note,
                Title = "Shared note",
                VisibleToPatient = true,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
            return 0;
        });

        var body = await patient.GetAsync("/api/v1/features");

        Assert.True(PatientRecordsOn(body));
        Assert.Equal(FeatureSources.Override, body["source"].GetString());
    }

    [Fact]
    public async Task The_clinic_that_last_saw_them_decides()
    {
        await OverrideAsync(Clinic, FeatureKeys.PatientRecords, true);
        var other = await World.NewClinicAsync("Other Clinic");
        await OverrideAsync(other, FeatureKeys.PatientRecords, false);
        var otherDoctor = await World.NewDoctorAsync(other, "Dr Other");

        var patient = await PatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(1)));
        Assert.True(PatientRecordsOn(await patient.GetAsync("/api/v1/features")));

        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(3), otherDoctor));

        Assert.False(PatientRecordsOn(await patient.GetAsync("/api/v1/features")));
    }

    [Fact]
    public async Task An_explicit_clinic_id_still_answers_for_that_clinic()
    {
        await OverrideAsync(Clinic, FeatureKeys.PatientRecords, true);
        var other = await World.NewClinicAsync("Other Clinic");
        var patient = await PatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));

        Assert.True(PatientRecordsOn(await patient.GetAsync("/api/v1/features")));
        var asked = await patient.GetAsync($"/api/v1/features?clinicId={other.Id}");
        Assert.False(PatientRecordsOn(asked));
    }

    [Fact]
    public async Task A_staff_caller_answers_for_their_clinic_and_an_anonymous_one_for_the_deployment()
    {
        await OverrideAsync(Clinic, FeatureKeys.PatientRecords, true);

        // Staff and doctor tokens carry a clinicId claim, which the feature scope already answers for.
        Assert.True(PatientRecordsOn(await Staff.GetAsync("/api/v1/features")));
        var anonymous = await World.Anonymous().GetAsync("/api/v1/features");
        Assert.False(PatientRecordsOn(anonymous));
    }
}
