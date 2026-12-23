using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Tests;

// F6.1 (issue #290): a clinic's own patient list. The roster is a name and a phone the clinic wrote down, next to the
// patients it has seen. It never links to an account and never opens a file.
public class ClinicRosterTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string List = "/api/v1/dashboard/patients";

    private Task<Guid> AddRosterAsync(string name, string phone, Clinic? clinic = null) => World.WithDbAsync(async d =>
    {
        var row = new ClinicPatient
        {
            ClinicId = (clinic ?? Clinic).Id,
            DisplayName = name,
            Phone = phone,
            Source = ClinicPatientSource.Import,
            AddedByUserId = ClinicAdmin.User!.Id,
            AddedAt = DateTime.UtcNow,
        };
        d.ClinicPatients.Add(row);
        await d.SaveChangesAsync();
        return row.Id;
    });

    private static async Task<string?> TotalAsync(Session session)
    {
        using var response = await session.Client.GetAsync(List);
        return response.Headers.TryGetValues("X-Total-Count", out var values) ? values.Single() : null;
    }

    private static List<System.Text.Json.JsonElement> Rows(Resp list) => [.. list.Body.EnumerateArray()];

    [Fact]
    public async Task A_roster_only_row_shows_with_the_files_name_and_phone_and_nothing_else()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var id = await AddRosterAsync("منى من الملف", "+201012345601");

        var list = await Staff.GetAsync(List);

        Assert.Equal(200, list.StatusCode);
        var row = Assert.Single(Rows(list));
        Assert.Equal(id, row.GetProperty("id").GetGuid());
        Assert.Equal("منى من الملف", row.GetProperty("fullName").GetString());
        Assert.Equal("+201012345601", row.GetProperty("phone").GetString());
        Assert.True(row.GetProperty("rosterOnly").GetBoolean());
        Assert.Equal(0, row.GetProperty("appointmentsCount").GetInt32());
        Assert.Equal(JsonValueKindNull, row.GetProperty("lastVisitAt").ValueKind);
        Assert.Equal("1", await TotalAsync(Staff));
    }

    private const System.Text.Json.JsonValueKind JsonValueKindNull = System.Text.Json.JsonValueKind.Null;

    [Fact]
    public async Task A_roster_only_patient_is_404_on_detail_medical_info_and_records()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        // The phone belongs to a platform account whose visits are all at another clinic: the roster must not reach it.
        var elsewhere = await World.NewClinicAsync("Elsewhere");
        var otherDoctor = await World.NewDoctorAsync(elsewhere, "Dr Elsewhere");
        var account = await World.NewPatientAsync();
        await World.BookAsync(account, await SlotAsync(TimeSpan.FromHours(2), otherDoctor));
        var rosterId = await AddRosterAsync("اسم الملف", account.User!.Phone);

        foreach (var id in new[] { rosterId, account.User.Id })
        {
            Assert.Equal(404, (await Staff.GetAsync($"{List}/{id}")).StatusCode);
            Assert.Equal(404, (await DoctorSession.GetAsync($"{List}/{id}")).StatusCode);
            Assert.Equal(404, (await Staff.PutAsync($"{List}/{id}/medical-info", new { bloodType = "A+" })).StatusCode);
            Assert.Equal(404, (await DoctorSession.PostAsync($"{List}/{id}/records", new { kind = "Note", title = "t", body = "b" })).StatusCode);
        }

        // And the list still shows only the file's own words for that phone.
        var row = Assert.Single(Rows(await Staff.GetAsync(List)));
        Assert.Equal("اسم الملف", row.GetProperty("fullName").GetString());
        Assert.True(row.GetProperty("rosterOnly").GetBoolean());
    }

    [Fact]
    public async Task A_doctor_who_is_not_the_admin_sees_no_roster_rows_but_the_admin_and_staff_do()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        await AddRosterAsync("اسم الملف", "+201012345608");

        var doctor = Rows(await DoctorSession.GetAsync(List));

        Assert.DoesNotContain(doctor, r => r.TryGetProperty("rosterOnly", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True);
        Assert.Empty(doctor);
        Assert.Single(Rows(await Staff.GetAsync(List)));
        Assert.Single(Rows(await ClinicAdmin.GetAsync(List)));
    }

    [Fact]
    public async Task A_phone_that_matches_a_visiting_account_shows_once_as_that_account()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(2)));
        await AddRosterAsync("اسم الملف", patient.User!.Phone);

        var list = await Staff.GetAsync(List);

        var row = Assert.Single(Rows(list));
        Assert.Equal(patient.User.Id, row.GetProperty("id").GetGuid());
        Assert.False(row.GetProperty("rosterOnly").GetBoolean());
        Assert.Equal("1", await TotalAsync(Staff));
        Assert.Equal(200, (await Staff.GetAsync($"{List}/{patient.User.Id}")).StatusCode);
    }

    [Fact]
    public async Task The_switch_off_hides_the_roster_and_refuses_its_endpoint()
    {
        Enable(FeatureKeys.PatientRecords);
        var id = await AddRosterAsync("اسم الملف", "+201012345602");

        var list = await Staff.GetAsync(List);

        Assert.Empty(Rows(list));
        Assert.Equal("0", await TotalAsync(Staff));
        Assert.Equal(403, (await ClinicAdmin.DeleteAsync($"{List}/roster/{id}")).StatusCode);
        Assert.Equal(1, await World.WithDbAsync(d => d.ClinicPatients.CountAsync(r => r.Id == id)));
    }

    [Fact]
    public async Task Clinic_As_roster_never_shows_in_clinic_B_and_clinic_B_cannot_remove_it()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var clinicB = await World.NewClinicAsync("Clinic B");
        var staffB = await World.LoginAsync(await World.NewStaffAsync(clinicB));
        var adminB = await World.LoginAsync(await World.NewStaffAsync(clinicB, isAdmin: true));
        var id = await AddRosterAsync("اسم الملف", "+201012345603");

        Assert.Empty(Rows(await staffB.GetAsync(List)));
        Assert.Equal(404, (await adminB.DeleteAsync($"{List}/roster/{id}")).StatusCode);
        Assert.Equal(1, await World.WithDbAsync(d => d.ClinicPatients.CountAsync(r => r.Id == id)));
    }

    [Fact]
    public async Task Only_the_clinic_admin_removes_a_row_and_the_audit_row_carries_no_name_or_phone()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var id = await AddRosterAsync("اسم سري", "+201012345604");

        Assert.Equal(403, (await Staff.DeleteAsync($"{List}/roster/{id}")).StatusCode);
        Assert.Equal(403, (await DoctorSession.DeleteAsync($"{List}/roster/{id}")).StatusCode);
        Assert.Equal(204, (await ClinicAdmin.DeleteAsync($"{List}/roster/{id}")).StatusCode);

        Assert.Empty(Rows(await Staff.GetAsync(List)));
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Entity == "clinicPatient").ToListAsync());
        var entry = Assert.Single(audit);
        Assert.Equal("clinicPatient.removed", entry.Action);
        Assert.DoesNotContain("اسم سري", entry.BeforeJson ?? "");
        Assert.DoesNotContain("201012345604", entry.BeforeJson ?? "");
        Assert.Equal(404, (await ClinicAdmin.DeleteAsync($"{List}/roster/{id}")).StatusCode);
    }

    [Fact]
    public async Task Search_finds_roster_rows_and_a_doctor_filter_leaves_them_out()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        await AddRosterAsync("نورا حسن", "+201012345605");
        await AddRosterAsync("آخر شخص", "+201012345606");

        var byName = Rows(await Staff.GetAsync($"{List}?search=نورا"));
        var byPhone = Rows(await Staff.GetAsync($"{List}?search=345606"));
        var byDoctor = Rows(await Staff.GetAsync($"{List}?doctorId={Doctor.Id}"));

        Assert.Equal("نورا حسن", Assert.Single(byName).GetProperty("fullName").GetString());
        Assert.Equal("آخر شخص", Assert.Single(byPhone).GetProperty("fullName").GetString());
        Assert.Empty(byDoctor);
    }

    [Fact]
    public async Task One_phone_cannot_be_on_a_clinics_roster_twice()
    {
        Enable(FeatureKeys.PatientImport);
        await AddRosterAsync("أول", "+201012345607");

        await Assert.ThrowsAnyAsync<DbUpdateException>(() => AddRosterAsync("ثاني", "+201012345607"));
    }

    private Task<Resp> TakeTheNumberAwayAsync() =>
        ClinicAdmin.PutAsync(
            "/api/v1/dashboard/permissions/roles/ClinicStaff",
            new { permissions = new Dictionary<string, bool> { [PermissionKeys.PatientsPhone] = false } });

    // F1.1 (patients.phone) reaches the roster: a caller without the key is given the name and no number.
    [Fact]
    public async Task Without_the_phone_key_a_roster_row_carries_no_number()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport, FeatureKeys.CustomPermissions);
        await AddRosterAsync("منى من الملف", "+201012345609");
        Assert.Equal(200, (await TakeTheNumberAwayAsync()).StatusCode);

        var staff = Assert.Single(Rows(await Staff.GetAsync(List)));
        var admin = Assert.Single(Rows(await ClinicAdmin.GetAsync(List)));

        Assert.Equal("منى من الملف", staff.GetProperty("fullName").GetString());
        Assert.Equal("", staff.GetProperty("phone").GetString());
        Assert.Equal("+201012345609", admin.GetProperty("phone").GetString());
    }

    [Fact]
    public async Task Without_the_phone_key_only_a_whole_number_finds_a_roster_row_by_phone()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport, FeatureKeys.CustomPermissions);
        await AddRosterAsync("نورا حسن", "+201012345610");
        Assert.Equal(200, (await TakeTheNumberAwayAsync()).StatusCode);

        // A fragment of the number matches names only, so it cannot be used to spell the number out.
        Assert.Empty(Rows(await Staff.GetAsync($"{List}?search=345610")));
        // A complete number finds the person, as it does for a visiting patient; so does the name.
        Assert.Single(Rows(await Staff.GetAsync($"{List}?search=01012345610")));
        Assert.Single(Rows(await Staff.GetAsync($"{List}?search=نورا")));
        // With the key (the admin), the fragment works as it always did.
        Assert.Single(Rows(await ClinicAdmin.GetAsync($"{List}?search=345610")));
    }
}
