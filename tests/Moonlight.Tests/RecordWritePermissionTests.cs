using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Ahmed, Dec 13, 2026: writing a patient record entry is the doctor's work. Reception used to be able to file one
// (POST /dashboard/patients/{id}/records answered 201), and the "clinic scope" line of the phase-2 spec allowed it.
// Reading the record and its access log is unchanged; the access log stays the clinic admin's.
public class RecordWritePermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static readonly byte[] Pdf = "%PDF-1.4\n%test\n"u8.ToArray();

    private async Task<(Session Patient, Guid UserId)> PatientAsync()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        return (patient, patient.User!.Id);
    }

    private Task<int> EntriesAsync(Guid userId) =>
        World.WithDbAsync(d => d.PatientRecordEntries.CountAsync(r => r.PatientUserId == userId));

    private async Task<Guid> EntryByDoctorAsync(Guid userId)
    {
        var created = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{userId}/records",
            new { kind = "Diagnosis", title = "Caries", visibleToPatient = true });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    [Fact]
    public async Task Reception_and_the_clinic_admin_cannot_write_a_record_entry()
    {
        var (_, userId) = await PatientAsync();

        foreach (var session in new[] { Staff, ClinicAdmin })
        {
            var created = await session.PostAsync(
                $"/api/v1/dashboard/patients/{userId}/records",
                new { kind = "Note", title = "Seen at reception", visibleToPatient = true });
            Assert.Equal(403, created.StatusCode);
            Assert.Equal(ErrorCodes.Forbidden, created.Code);
        }

        Assert.Equal(0, await EntriesAsync(userId));
    }

    [Fact]
    public async Task The_doctor_writes_the_entry_and_reception_still_reads_the_record()
    {
        var (_, userId) = await PatientAsync();
        await EntryByDoctorAsync(userId);

        var detail = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}");
        Assert.Equal(200, detail.StatusCode);
        Assert.Contains(
            detail.Body.GetProperty("records").EnumerateArray(),
            r => r.GetProperty("title").GetString() == "Caries");
    }

    [Fact]
    public async Task Reception_cannot_edit_delete_or_attach_a_file_to_an_entry()
    {
        var (_, userId) = await PatientAsync();
        var entry = await EntryByDoctorAsync(userId);

        foreach (var session in new[] { Staff, ClinicAdmin })
        {
            var edited = await session.PutAsync($"/api/v1/dashboard/records/{entry}", new { kind = "Note", title = "Rewritten" });
            Assert.Equal(403, edited.StatusCode);

            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(Pdf), "file", "scan.pdf");
            using var upload = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboard/records/{entry}/attachment") { Content = form };
            Assert.Equal(403, (int)(await session.Client.SendAsync(upload)).StatusCode);

            var deleted = await session.DeleteAsync($"/api/v1/dashboard/records/{entry}");
            Assert.Equal(403, deleted.StatusCode);
        }

        var stored = await World.WithDbAsync(d => d.PatientRecordEntries.AsNoTracking().FirstAsync(r => r.Id == entry));
        Assert.Equal("Caries", stored.Title);
        Assert.Null(stored.AttachmentFile);
    }

    // The two things Ahmed kept as they were: the trail is the clinic admin's, and the entry's own read is open to staff.
    [Fact]
    public async Task The_access_log_stays_the_clinic_admins_and_the_read_stays_open_to_staff()
    {
        var (_, userId) = await PatientAsync();
        var entry = await EntryByDoctorAsync(userId);

        Assert.Equal(200, (await ClinicAdmin.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log")).StatusCode);
        Assert.Equal(403, (await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log")).StatusCode);
        // The entry stays readable to staff through the patient page; only the file and the trail are gated.
        Assert.Equal(404, (int)(await Staff.Client.GetAsync($"/api/v1/dashboard/records/{entry}/attachment")).StatusCode);
    }

    // Medical info and the dental chart are not record entries; they keep the clinic-scope rule they had.
    [Fact]
    public async Task Medical_info_and_the_chart_stay_open_to_staff()
    {
        var (_, userId) = await PatientAsync();
        await EntryByDoctorAsync(userId);

        Assert.Equal(200, (await Staff.PutAsync($"/api/v1/dashboard/patients/{userId}/medical-info", new { bloodType = "A+" })).StatusCode);
        Assert.Equal(201, (await Staff.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 11, condition = "Caries" })).StatusCode);
    }
}
