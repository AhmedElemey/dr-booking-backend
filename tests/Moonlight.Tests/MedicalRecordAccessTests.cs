using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The audit trail of a patient's medical record: every open and every change is recorded, only a clinic
// admin can read it, and the rows cannot be altered or deleted afterwards.
public class MedicalRecordAccessTests(PostgresFixture db) : Phase2TestBase(db, new Dictionary<string, string?>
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
        // Writing a record entry is the doctor's work (reception is refused): the trail starts with a doctor's entry.
        var entry = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/records", new { kind = "Attachment", title = "X-ray", visibleToPatient = true });
        Assert.Equal(201, entry.StatusCode);
        return (patient, patient.User.Id, entry.Id);
    }

    private async Task UploadAsync(Guid entry)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Pdf), "file", "scan.pdf");
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboard/records/{entry}/attachment") { Content = form };
        using var response = await DoctorSession.Client.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
    }

    private async Task<List<(string Resource, string Action)>> LogAsync(Guid userId) =>
        (await ClinicAdmin.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log")).Body.EnumerateArray()
            .Select(r => (r.GetProperty("resource").GetString()!, r.GetProperty("action").GetString()!)).ToList();

    // A family member the clinic has never seen is not its business: no file, no medical info.
    [Fact]
    public async Task A_clinic_only_sees_a_family_member_it_has_booked_for()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.FamilyAccounts);
        var patient = await World.NewPatientAsync();
        var member = await patient.PostAsync("/api/v1/me/family", new { fullName = "Kid", relation = "Child", dateOfBirth = "2015-01-01" });
        Assert.Equal(201, member.StatusCode);
        var memberId = member.Id;
        var userId = patient.User!.Id;

        Assert.Equal(404, (await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}?familyMemberId={memberId}")).StatusCode);
        Assert.Equal(404, (await Staff.PutAsync($"/api/v1/dashboard/patients/{userId}/medical-info", new { familyMemberId = memberId, bloodType = "A+" })).StatusCode);

        // Booked for the member in this clinic, so now it may see the member.
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id, familyMemberId = memberId });
        Assert.Equal(201, booked.StatusCode);

        Assert.Equal(200, (await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}?familyMemberId={memberId}")).StatusCode);
        Assert.Equal(200, (await Staff.PutAsync($"/api/v1/dashboard/patients/{userId}/medical-info", new { familyMemberId = memberId, bloodType = "A+" })).StatusCode);
    }

    [Fact]
    public async Task Every_open_and_change_of_a_record_is_logged()
    {
        var (patient, userId, entry) = await EntryAsync();
        Assert.Equal(200, (int)(await Staff.Client.GetAsync($"/api/v1/dashboard/patients/{userId}")).StatusCode);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/records/{entry}", new { kind = "Attachment", title = "X-ray 2", visibleToPatient = true })).StatusCode);
        await UploadAsync(entry);
        Assert.Equal(200, (int)(await Staff.Client.GetAsync($"/api/v1/dashboard/records/{entry}/attachment")).StatusCode);
        Assert.Equal(200, (await Staff.PutAsync($"/api/v1/dashboard/patients/{userId}/medical-info", new { bloodType = "A-" })).StatusCode);
        Assert.Equal(201, (await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 11, condition = "Caries" })).StatusCode);
        Assert.Equal(200, (int)(await patient.Client.GetAsync("/api/v1/me/records")).StatusCode);

        var log = await LogAsync(userId);
        Assert.Contains(("Attachment", "Created"), log);
        Assert.Contains(("Attachment", "Updated"), log);
        Assert.Contains(("Attachment", "Uploaded"), log);
        Assert.Contains(("Attachment", "Downloaded"), log);
        Assert.Contains(("MedicalInfo", "Updated"), log);
        Assert.Contains(("Chart", "Created"), log);
        // Once for the clinic opening the file, once for the patient opening their own records.
        Assert.Equal(2, log.Count(r => r == ("PatientRecord", "Viewed")));
    }

    [Fact]
    public async Task Only_a_clinic_admin_can_read_the_trail()
    {
        var (patient, userId, _) = await EntryAsync();

        Assert.Equal(200, (int)(await ClinicAdmin.Client.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log")).StatusCode);
        Assert.Equal(403, (int)(await Staff.Client.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log")).StatusCode);
        Assert.Equal(403, (int)(await patient.Client.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log")).StatusCode);

        var otherAdmin = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync("Other"), isAdmin: true));
        Assert.Equal(404, (int)(await otherAdmin.Client.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log")).StatusCode);
    }

    // The trail grows with every open, so it is read one page at a time; the total rides in a header.
    [Fact]
    public async Task The_trail_is_paged_newest_first_and_reports_its_total()
    {
        var (_, userId, _) = await EntryAsync();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(200, (int)(await Staff.Client.GetAsync($"/api/v1/dashboard/patients/{userId}")).StatusCode);
        }

        var total = await World.WithDbAsync(d => d.MedicalRecordAccesses.CountAsync(a => a.PatientUserId == userId));
        Assert.True(total >= 4);

        using var raw = await ClinicAdmin.Client.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log?page=1&pageSize=2");
        Assert.Equal(200, (int)raw.StatusCode);
        Assert.Equal(total.ToString(System.Globalization.CultureInfo.InvariantCulture), raw.Headers.GetValues("X-Total-Count").Single());

        var first = await PageAsync(userId, 1);
        var second = await PageAsync(userId, 2);
        Assert.Equal(2, first.Count);
        Assert.Equal(2, second.Count);
        Assert.Empty(first.Intersect(second));

        var newest = await World.WithDbAsync(d => d.MedicalRecordAccesses
            .Where(a => a.PatientUserId == userId)
            .OrderByDescending(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => a.Id).FirstAsync());
        Assert.Equal(newest, first[0]);

        // A page size beyond the cap is a validation error, not a silent clamp.
        Assert.Equal(400, (int)(await ClinicAdmin.Client.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log?pageSize=101")).StatusCode);
        Assert.Equal(400, (int)(await ClinicAdmin.Client.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log?page=0")).StatusCode);
    }

    private async Task<List<Guid>> PageAsync(Guid userId, int page) =>
        (await ClinicAdmin.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log?page={page}&pageSize=2")).Body
            .EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();

    [Fact]
    public async Task Rows_cannot_be_updated_or_deleted()
    {
        var (_, userId, _) = await EntryAsync();
        Assert.True(await World.WithDbAsync(d => d.MedicalRecordAccesses.CountAsync(a => a.PatientUserId == userId)) > 0);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            World.WithDbAsync(d => d.Database.ExecuteSqlRawAsync("UPDATE medical_record_accesses SET action = 'Viewed'")));
        await Assert.ThrowsAnyAsync<Exception>(() =>
            World.WithDbAsync(d => d.Database.ExecuteSqlRawAsync("DELETE FROM medical_record_accesses")));
        await Assert.ThrowsAnyAsync<Exception>(() =>
            World.WithDbAsync(d => d.Database.ExecuteSqlRawAsync("TRUNCATE medical_record_accesses")));
    }

    [Fact]
    public async Task A_patient_with_nothing_shared_opens_their_records_without_a_log_row()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        Assert.Equal(200, (int)(await patient.Client.GetAsync("/api/v1/me/records")).StatusCode);
        var userId = patient.User!.Id;
        Assert.Equal(0, await World.WithDbAsync(d => d.MedicalRecordAccesses.CountAsync(a => a.PatientUserId == userId)));
    }
}
