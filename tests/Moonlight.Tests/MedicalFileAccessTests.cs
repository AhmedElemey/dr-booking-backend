using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The audit trail of patient medical files: every upload, download and deletion is recorded, the rows
// outlive the record entry, and only the clinic that owns the file can read them.
public class MedicalFileAccessTests(PostgresFixture db) : Phase2TestBase(db, new Dictionary<string, string?>
{
    ["Storage:RecordsPath"] = Path.Combine(Path.GetTempPath(), "moonlight-records-" + Guid.NewGuid().ToString("N")),
    ["Storage:PublicBaseUrl"] = "https://api.example.test",
})
{
    private static readonly byte[] Pdf = "%PDF-1.4\n%test\n"u8.ToArray();

    private async Task<(Session Patient, Guid UserId, Guid Entry)> EntryAsync()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var entry = await Staff.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/records", new { kind = "Attachment", title = "X-ray", visibleToPatient = true });
        Assert.Equal(201, entry.StatusCode);
        return (patient, patient.User.Id, entry.Id);
    }

    private async Task UploadAsync(Guid entry)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Pdf), "file", "scan.pdf");
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboard/records/{entry}/attachment") { Content = form };
        using var response = await Staff.Client.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
    }

    [Fact]
    public async Task Every_touch_of_a_medical_file_is_recorded_and_survives_the_entry_being_deleted()
    {
        var (patient, userId, entry) = await EntryAsync();

        await UploadAsync(entry);
        Assert.Equal(200, (int)(await Staff.Client.GetAsync($"/api/v1/dashboard/records/{entry}/attachment")).StatusCode);
        Assert.Equal(200, (int)(await patient.Client.GetAsync($"/api/v1/me/records/{entry}/attachment")).StatusCode);

        var rows = (await Staff.GetAsync($"/api/v1/dashboard/records/{entry}/access-log")).Body.EnumerateArray().ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(1, rows.Count(r => r.GetProperty("action").GetString() == "Uploaded"));
        Assert.Equal(2, rows.Count(r => r.GetProperty("action").GetString() == "Downloaded"));
        Assert.All(rows, r => Assert.Equal(userId, r.GetProperty("patientUserId").GetGuid()));
        Assert.All(rows, r => Assert.NotEqual(System.Text.Json.JsonValueKind.Null, r.GetProperty("actorName").ValueKind));

        Assert.Equal(204, (await Staff.DeleteAsync($"/api/v1/dashboard/records/{entry}")).StatusCode);
        Assert.Equal(4, await World.WithDbAsync(d => d.MedicalFileAccesses.AsNoTracking().CountAsync(a => a.RecordEntryId == entry)));
        Assert.Equal(1, await World.WithDbAsync(d => d.MedicalFileAccesses.AsNoTracking().CountAsync(a => a.Action == MedicalFileAction.Deleted)));
    }

    [Fact]
    public async Task The_audit_trail_is_readable_only_by_the_clinic_that_owns_the_file()
    {
        var (patient, _, entry) = await EntryAsync();
        await UploadAsync(entry);

        Assert.Equal(200, (int)(await Staff.Client.GetAsync($"/api/v1/dashboard/records/{entry}/access-log")).StatusCode);

        var otherClinicStaff = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync("Other")));
        Assert.Equal(404, (int)(await otherClinicStaff.Client.GetAsync($"/api/v1/dashboard/records/{entry}/access-log")).StatusCode);

        var patientStatus = (int)(await patient.Client.GetAsync($"/api/v1/dashboard/records/{entry}/access-log")).StatusCode;
        Assert.True(patientStatus is 401 or 403, $"a patient must not read the clinic audit trail (got {patientStatus})");
    }
}
