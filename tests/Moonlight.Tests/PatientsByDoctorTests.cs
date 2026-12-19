using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 2 of the clinic requests: the patients screen can show the patients of one doctor, so a clinic with several
// doctors can answer "who does Dr X see" without reading every file.
public class PatientsByDoctorTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Guid VisitA, Guid VisitB, Session PatientA, Session PatientB)> TwoDoctorsAsync()
    {
        Enable(FeatureKeys.PatientRecords);
        var other = await World.NewDoctorAsync(Clinic, "Dr Other");
        var patientA = await World.NewPatientAsync();
        var patientB = await World.NewPatientAsync();
        var a = await World.BookAsync(patientA, await SlotAsync(TimeSpan.FromHours(2), Doctor));
        var b = await World.BookAsync(patientB, await SlotAsync(TimeSpan.FromHours(2), other));
        return (a, b, patientA, patientB);
    }

    private static Guid[] Ids(Resp list) =>
        [.. list.Body.EnumerateArray().Select(p => p.GetProperty("id").GetGuid())];

    [Fact]
    public async Task The_list_narrows_to_one_doctors_patients()
    {
        var (_, _, patientA, patientB) = await TwoDoctorsAsync();

        var all = await Staff.GetAsync("/api/v1/dashboard/patients");
        Assert.Equal(200, all.StatusCode);
        Assert.Equal(2, Ids(all).Length);

        var mine = await Staff.GetAsync($"/api/v1/dashboard/patients?doctorId={Doctor.Id}");

        Assert.Equal(200, mine.StatusCode);
        Assert.Equal([patientA.User!.Id], Ids(mine));
        Assert.DoesNotContain(patientB.User!.Id, Ids(mine));
    }

    // A patient who booked with the doctor and never came is still that doctor's patient: the visit is what ties them.
    [Fact]
    public async Task A_patient_who_did_not_turn_up_still_shows_under_the_doctor()
    {
        var (visitA, _, patientA, _) = await TwoDoctorsAsync();
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(visitA)}/no-show")).StatusCode);

        var mine = await Staff.GetAsync($"/api/v1/dashboard/patients?doctorId={Doctor.Id}");

        Assert.Equal([patientA.User!.Id], Ids(mine));
    }

    // A cancelled booking was never a visit, so it does not put the patient under that doctor.
    [Fact]
    public async Task A_cancelled_booking_does_not_put_the_patient_under_the_doctor()
    {
        var (visitA, _, patientA, _) = await TwoDoctorsAsync();
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(visitA)}/cancel", new { reason = "خطة اتغيرت" })).StatusCode);

        var mine = await Staff.GetAsync($"/api/v1/dashboard/patients?doctorId={Doctor.Id}");

        Assert.DoesNotContain(patientA.User!.Id, Ids(mine));
    }

    [Fact]
    public async Task A_doctor_with_no_patients_answers_an_empty_list()
    {
        await TwoDoctorsAsync();

        var none = await Staff.GetAsync($"/api/v1/dashboard/patients?doctorId={Guid.NewGuid()}");

        Assert.Equal(200, none.StatusCode);
        Assert.Empty(Ids(none));
    }

    // The search box and the doctor filter narrow together instead of replacing each other.
    [Fact]
    public async Task The_search_and_the_doctor_filter_narrow_together()
    {
        var (_, _, patientA, _) = await TwoDoctorsAsync();

        var byPhone = await Staff.GetAsync($"/api/v1/dashboard/patients?doctorId={Doctor.Id}&search={patientA.User!.Phone}");
        Assert.Equal([patientA.User!.Id], Ids(byPhone));

        var wrongPhone = await Staff.GetAsync($"/api/v1/dashboard/patients?doctorId={Doctor.Id}&search=01000000000");
        Assert.Empty(Ids(wrongPhone));
    }
}
