using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Ahmed, Dec 23, 2026 (F4.1): a visit can say when the patient comes back. The doctor's follow-up is a number of days
// and a clinic-local due date, it is optional so a dashboard build that sends nothing keeps working, and the switch
// guards only the follow-up, never the closing of a visit.
public class FollowUpVisitTests(PostgresFixture db) : Phase2TestBase(db)
{
    // A visit the desk can close: booked two hours out, then the clock moved past it.
    private async Task<(Guid Id, Session Patient)> VisitToCloseAsync(Doctor? doctor = null)
    {
        var slot = await SlotAsync(TimeSpan.FromHours(2), doctor);
        var patient = await World.NewPatientAsync();
        var id = await World.BookAsync(patient, slot);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        return (id, patient);
    }

    private static string LocalDate(DateTime now) => ClinicTime.LocalDate(now, Cairo).ToString("yyyy-MM-dd");

    [Fact]
    public async Task Fourteen_days_sets_a_due_date_fourteen_clinic_days_out()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var (id, _) = await VisitToCloseAsync();

        var done = await Staff.PostAsync($"{Dash(id)}/complete", new { followUpDays = 14 });

        Assert.Equal(200, done.StatusCode);
        Assert.Equal("Completed", done["status"].GetString());
        Assert.Equal(14, done["followUpDays"].GetInt32());
        Assert.Equal(LocalDate(Now.AddDays(14)), done["followUpOn"].GetString());
    }

    [Fact]
    public async Task No_body_leaves_both_null_and_keeps_todays_call_working()
    {
        // The switch is off, which is every clinic until it turns the feature on: closing a visit must work exactly as
        // it did before this PR, and a dashboard build that sends no follow-up must not be told about one.
        Disable(FeatureKeys.FollowUpVisits);
        var (id, _) = await VisitToCloseAsync();

        var done = await Staff.PostAsync($"{Dash(id)}/complete");

        Assert.Equal(200, done.StatusCode);
        Assert.Equal("Completed", done["status"].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, done["followUpDays"].ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, done["followUpOn"].ValueKind);
    }

    [Fact]
    public async Task Zero_negative_and_366_are_rejected()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var (id, _) = await VisitToCloseAsync();

        foreach (var days in new[] { 0, -1, 366 })
        {
            var refused = await Staff.PostAsync($"{Dash(id)}/complete", new { followUpDays = days });
            Assert.Equal(400, refused.StatusCode);
            Assert.Equal("VALIDATION_FAILED", refused.Code);
        }

        // Nothing was written by the refused calls: the visit is still open and carries no follow-up.
        var open = await Staff.GetAsync(Dash(id));
        Assert.Equal("Confirmed", open["status"].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, open["followUpOn"].ValueKind);
    }

    [Fact]
    public async Task The_patient_sees_their_own_follow_up()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var (id, patient) = await VisitToCloseAsync();
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/complete", new { followUpDays = 30 })).StatusCode);

        var own = await patient.GetAsync(Patient(id));

        Assert.Equal(200, own.StatusCode);
        Assert.Equal(30, own["followUpDays"].GetInt32());
        Assert.Equal(LocalDate(Now.AddDays(30)), own["followUpOn"].GetString());
    }

    [Fact]
    public async Task Another_clinics_visit_is_404()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var otherDoctor = await World.NewDoctorAsync(await World.NewClinicAsync());
        var (otherId, _) = await VisitToCloseAsync(otherDoctor);

        var refused = await Staff.PostAsync($"{Dash(otherId)}/complete", new { followUpDays = 14 });

        Assert.Equal(404, refused.StatusCode);
    }

    [Fact]
    public async Task The_switch_off_refuses_the_follow_up_and_still_closes_the_visit()
    {
        Disable(FeatureKeys.FollowUpVisits);
        var (id, _) = await VisitToCloseAsync();

        var refused = await Staff.PostAsync($"{Dash(id)}/complete", new { followUpDays = 14 });
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);

        // The refusal is the follow-up's, not the visit's: the same call without one closes the visit.
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/complete")).StatusCode);
    }

    [Fact]
    public async Task Correcting_a_completed_visit_to_a_no_show_takes_the_follow_up_with_it()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var (id, patient) = await VisitToCloseAsync();
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/complete", new { followUpDays = 14 })).StatusCode);

        // The visit did not happen after all: the date the doctor set must not survive on a no-show.
        var corrected = await ClinicAdmin.PostAsync($"{Dash(id)}/correct-status", new { toStatus = "NoShow", reason = "PatientNeverCame" });

        Assert.Equal(200, corrected.StatusCode);
        Assert.Equal("NoShow", corrected["status"].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, corrected["followUpDays"].ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, corrected["followUpOn"].ValueKind);
        var own = await patient.GetAsync(Patient(id));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, own["followUpOn"].ValueKind);
    }
}
