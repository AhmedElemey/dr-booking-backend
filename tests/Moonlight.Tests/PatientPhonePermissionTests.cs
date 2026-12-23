using System.Text.Json;

using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Tests;

// Ahmed, Dec 23, 2026 (F1.1): the patient's number is a permission of its own, patients.phone. Both roles hold it by
// default, so a clinic that never opens the permissions screen sees exactly what it sees today; a clinic that takes it
// away gets the number withheld by the server, not hidden by a screen; and the patient keeps their own number on their
// own account.
public class PatientPhonePermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    // A visit the clinic has in its diary, so the patient is on the desk's agenda, in its patient list and on its file.
    private async Task<(Guid Id, Session Patient)> BookedAsync()
    {
        var slot = await SlotAsync(TimeSpan.FromDays(1));
        var patient = await World.NewPatientAsync();
        return (await World.BookAsync(patient, slot), patient);
    }

    // The desk's week, wide enough to hold the booking whatever the clock says.
    private string Week()
    {
        var from = Today(Now).AddDays(-1);
        var to = from.AddDays(3);
        return $"?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}";
    }

    private Task<Resp> AgendaAsync(Session session) => session.GetAsync("/api/v1/dashboard/appointments" + Week());

    private Task<Resp> PatientListAsync(Session session) => session.GetAsync("/api/v1/dashboard/patients");

    private Task<Resp> TakeTheNumberAwayAsync() =>
        ClinicAdmin.PutAsync(
            "/api/v1/dashboard/permissions/roles/ClinicStaff",
            new { permissions = new Dictionary<string, bool> { [PermissionKeys.PatientsPhone] = false } });

    private static JsonElement AgendaRow(Resp response, Guid id)
    {
        Assert.Equal(200, response.StatusCode);
        return response.Body.GetProperty("items").EnumerateArray().First(x => x.GetProperty("id").GetGuid() == id);
    }

    // The patient list answers a bare array, not the paged envelope the agenda uses.
    private static JsonElement PatientRow(Resp response, Guid patientId)
    {
        Assert.Equal(200, response.StatusCode);
        return response.Body.EnumerateArray().First(x => x.GetProperty("id").GetGuid() == patientId);
    }

    private static string? AgendaPhone(JsonElement row) => row.GetProperty("patient").GetProperty("phone").GetString();

    [Fact]
    public async Task A_staff_member_without_the_key_gets_no_number_in_the_agenda_the_detail_and_the_patient_list()
    {
        var (id, patient) = await BookedAsync();
        Enable(FeatureKeys.PatientRecords, FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await TakeTheNumberAwayAsync()).StatusCode);

        Assert.Equal("", AgendaPhone(AgendaRow(await AgendaAsync(Staff), id)));
        Assert.Equal("", (await Staff.GetAsync(Dash(id)))["patient"].GetProperty("phone").GetString());
        Assert.Equal("", PatientRow(await PatientListAsync(Staff), patient.User!.Id).GetProperty("phone").GetString());

        // The doctor's own default is untouched by a row written for reception.
        Assert.Equal(patient.User.Phone, AgendaPhone(AgendaRow(await AgendaAsync(DoctorSession), id)));
    }

    [Fact]
    public async Task The_admin_always_has_the_number()
    {
        var (id, patient) = await BookedAsync();
        Enable(FeatureKeys.PatientRecords, FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await TakeTheNumberAwayAsync()).StatusCode);

        // The admin floor is not a role row: the clinic's owner keeps the number whatever the matrix says.
        Assert.Equal(patient.User!.Phone, AgendaPhone(AgendaRow(await AgendaAsync(ClinicAdmin), id)));
        Assert.Equal(patient.User.Phone, (await ClinicAdmin.GetAsync(Dash(id)))["patient"].GetProperty("phone").GetString());
        Assert.Equal(patient.User.Phone, PatientRow(await PatientListAsync(ClinicAdmin), patient.User.Id).GetProperty("phone").GetString());
    }

    [Fact]
    public async Task With_the_switch_off_everybody_keeps_todays_answer()
    {
        var (id, patient) = await BookedAsync();
        Enable(FeatureKeys.PatientRecords);
        Disable(FeatureKeys.CustomPermissions);

        // The rows stay in the table; the switch decides whether they are read at all, and today's rules are the defaults.
        Assert.Equal(patient.User!.Phone, AgendaPhone(AgendaRow(await AgendaAsync(Staff), id)));
        Assert.Equal(patient.User.Phone, (await Staff.GetAsync(Dash(id)))["patient"].GetProperty("phone").GetString());
        Assert.Equal(patient.User.Phone, PatientRow(await PatientListAsync(Staff), patient.User.Id).GetProperty("phone").GetString());
    }

    [Fact]
    public async Task A_number_that_is_hidden_cannot_be_spelled_out_through_the_search()
    {
        var (_, patient) = await BookedAsync();
        Enable(FeatureKeys.PatientRecords, FeatureKeys.CustomPermissions);

        var phone = patient.User!.Phone;
        var local = phone.Replace("+20", "0");
        var fragment = phone[^4..];

        // With the key, the search works as it always did: a fragment of the number finds the patient.
        var seen = await ClinicAdmin.GetAsync($"/api/v1/dashboard/patients?search={fragment}");
        Assert.Equal(200, seen.StatusCode);
        Assert.Contains(phone, seen.Body.ToString());

        Assert.Equal(200, (await TakeTheNumberAwayAsync()).StatusCode);

        // Without it, a fragment finds nobody: narrowing the search digit by digit cannot spell out the number.
        var byFragment = await Staff.GetAsync($"/api/v1/dashboard/patients?search={fragment}");
        Assert.Equal(200, byFragment.StatusCode);
        Assert.Empty(byFragment.Body.EnumerateArray());

        // A complete number still finds the patient the desk is holding a number for; the row carries no number back.
        var byWhole = await Staff.GetAsync($"/api/v1/dashboard/patients?search={local}");
        Assert.Equal(200, byWhole.StatusCode);
        var row = Assert.Single(byWhole.Body.EnumerateArray());
        Assert.Equal(patient.User.Id, row.GetProperty("id").GetGuid());
        Assert.Equal("", row.GetProperty("phone").GetString());
    }

    [Fact]
    public async Task The_patient_keeps_their_own_number_on_their_own_account()
    {
        var (id, patient) = await BookedAsync();
        Enable(FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await TakeTheNumberAwayAsync()).StatusCode);

        // The clinic's matrix has no say over the number the patient reads back on their own account, and the visit the
        // patient reads is their own: the gate is on the clinic's side of the wall, not the patient's.
        Assert.Equal(patient.User!.Phone, (await patient.GetAsync("/api/v1/me"))["phone"].GetString());
        Assert.Equal(200, (await patient.GetAsync(Patient(id))).StatusCode);
    }
}
