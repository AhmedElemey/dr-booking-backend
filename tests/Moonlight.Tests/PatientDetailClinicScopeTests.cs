using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// One patient, two clinics that have both seen them. Everything the dashboard shows about that patient is the calling
// clinic's own record: its appointments, its record entries, its chart, its access log and its medical info. The other
// clinic's rows never appear in the payload, and a clinic that has never seen the patient gets 404 rather than a file
// it does not own.
public class PatientDetailClinicScopeTests(PostgresFixture db) : Phase2TestBase(db)
{
    // A second clinic, with its own doctor and clinic admin, that the shared patient also visits.
    private async Task<(Clinic Clinic, Doctor Doctor, Session Admin, Slot Slot)> OtherClinicAsync(string name = "Other Clinic")
    {
        var clinic = await World.NewClinicAsync(name);
        var doctor = await World.NewDoctorAsync(clinic, name + " Doctor");
        var admin = await World.LoginAsync(await World.NewStaffAsync(clinic, isAdmin: true));
        var slot = await World.NewSlotAsync(doctor, TimeSpan.FromDays(4));
        return (clinic, doctor, admin, slot);
    }

    private static string Detail(Guid userId) => $"/api/v1/dashboard/patients/{userId}";
    private static string MedicalInfo(Guid userId) => $"/api/v1/dashboard/patients/{userId}/medical-info";
    private static string Records(Guid userId) => $"/api/v1/dashboard/patients/{userId}/records";
    private static string Chart(Guid userId) => $"/api/v1/dashboard/patients/{userId}/chart";
    private static string AccessLog(Guid userId) => $"/api/v1/dashboard/patients/{userId}/access-log";

    [Fact]
    public async Task A_shared_patient_shows_each_clinic_only_its_own_rows()
    {
        Enable(FeatureKeys.PatientRecords);
        var (_, otherDoctor, otherAdmin, otherSlot) = await OtherClinicAsync();

        var patient = await World.NewPatientAsync();
        var userId = patient.User!.Id;
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        await World.BookAsync(patient, otherSlot);

        // Each clinic writes its own medical info, record entry and chart finding for the same patient.
        Assert.Equal(200, (await ClinicAdmin.PutAsync(MedicalInfo(userId), new { allergies = "A clinic only" })).StatusCode);
        Assert.Equal(201, (await ClinicAdmin.PostAsync(Records(userId), new { kind = "Note", title = "A clinic note" })).StatusCode);
        Assert.Equal(201, (await ClinicAdmin.PostAsync(Chart(userId), new { tooth = 11, condition = "Caries" })).StatusCode);
        Assert.Equal(200, (await otherAdmin.PutAsync(MedicalInfo(userId), new { allergies = "B clinic only" })).StatusCode);
        Assert.Equal(201, (await otherAdmin.PostAsync(Records(userId), new { kind = "Note", title = "B clinic note" })).StatusCode);
        Assert.Equal(201, (await otherAdmin.PostAsync(Chart(userId), new { tooth = 36, condition = "Caries" })).StatusCode);

        var detail = await ClinicAdmin.GetAsync(Detail(userId));
        Assert.Equal(200, detail.StatusCode);

        // Appointments: only this clinic's, so the other clinic's doctor is never in the payload.
        var appointments = detail["appointments"].EnumerateArray().ToList();
        Assert.NotEmpty(appointments);
        Assert.All(appointments, a => Assert.NotEqual(otherDoctor.Id, a.GetProperty("doctor").GetProperty("id").GetGuid()));

        // Record entries, medical info and chart: only this clinic's.
        var records = detail["records"].EnumerateArray().Select(r => r.GetProperty("title").GetString()).ToList();
        Assert.Contains("A clinic note", records);
        Assert.DoesNotContain("B clinic note", records);
        Assert.Equal("A clinic only", detail["medicalInfo"].GetProperty("allergies").GetString());
        var chart = await ClinicAdmin.GetAsync(Chart(userId));
        Assert.Equal(new[] { 11 }, chart["entries"].EnumerateArray().Select(e => e.GetProperty("tooth").GetInt32()).ToArray());

        // The access log is this clinic's trail only: the other clinic's admin never appears in it.
        var access = await ClinicAdmin.GetAsync(AccessLog(userId));
        Assert.Equal(200, access.StatusCode);
        var actors = access.Body.EnumerateArray().Select(r => r.GetProperty("actorUserId").GetGuid()).ToList();
        Assert.DoesNotContain(otherAdmin.User!.Id, actors);

        // And the other clinic sees its own rows, not this one's.
        var otherDetail = await otherAdmin.GetAsync(Detail(userId));
        Assert.Equal(200, otherDetail.StatusCode);
        Assert.All(otherDetail["appointments"].EnumerateArray(),
            a => Assert.NotEqual(Doctor.Id, a.GetProperty("doctor").GetProperty("id").GetGuid()));
        var otherRecords = otherDetail["records"].EnumerateArray().Select(r => r.GetProperty("title").GetString()).ToList();
        Assert.Contains("B clinic note", otherRecords);
        Assert.DoesNotContain("A clinic note", otherRecords);
        Assert.Equal("B clinic only", otherDetail["medicalInfo"].GetProperty("allergies").GetString());
        var otherChart = await otherAdmin.GetAsync(Chart(userId));
        Assert.Equal(new[] { 36 }, otherChart["entries"].EnumerateArray().Select(e => e.GetProperty("tooth").GetInt32()).ToArray());
    }

    [Fact]
    public async Task A_clinic_that_never_saw_the_patient_reads_and_writes_nothing()
    {
        Enable(FeatureKeys.PatientRecords);
        var (otherClinic, _, _, otherSlot) = await OtherClinicAsync();

        var patient = await World.NewPatientAsync();
        var userId = patient.User!.Id;
        await World.BookAsync(patient, otherSlot);
        var otherAdmin = await World.LoginAsync(await World.NewStaffAsync(otherClinic, isAdmin: true));
        Assert.Equal(200, (await otherAdmin.PutAsync(MedicalInfo(userId), new { allergies = "B clinic only" })).StatusCode);

        // This clinic has never seen the patient: every patient route answers 404 and nothing is written.
        Assert.Equal(404, (await ClinicAdmin.GetAsync(Detail(userId))).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.PutAsync(MedicalInfo(userId), new { allergies = "intruder" })).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.PostAsync(Records(userId), new { kind = "Note", title = "intruder" })).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.GetAsync(Chart(userId))).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.PostAsync(Chart(userId), new { tooth = 11, condition = "Caries" })).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.GetAsync(AccessLog(userId))).StatusCode);

        var (infoCount, recordCount, chartCount) = await World.WithDbAsync(async d => (
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(
                d.PatientMedicalInfos.Where(m => m.PatientUserId == userId && m.ClinicId == Clinic.Id)),
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(
                d.PatientRecordEntries.Where(r => r.PatientUserId == userId && r.ClinicId == Clinic.Id)),
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(
                d.ToothEntries.Where(t => t.PatientUserId == userId && t.ClinicId == Clinic.Id))));
        Assert.Equal(0, infoCount);
        Assert.Equal(0, recordCount);
        Assert.Equal(0, chartCount);

        // The other clinic's own row is untouched.
        var otherAllergies = await World.WithDbAsync(d => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(
            d.PatientMedicalInfos.Where(m => m.PatientUserId == userId).Select(m => m.Allergies)));
        Assert.Equal("B clinic only", otherAllergies);
    }
}
