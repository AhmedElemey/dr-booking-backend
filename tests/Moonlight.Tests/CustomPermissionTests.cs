using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Team;

namespace Moonlight.Tests;

// Ahmed, Dec 19, 2026: the clinic's owner sets, per member or per role, what they see and edit; today's rules stay the
// default; the server enforces it, not the screen; every change is logged; and an admin's rights cannot be taken away -
// including the doctor who owns his clinic, which he asked for a test of by name.
public class CustomPermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task<Resp> SetRoleAsync(Session session, string role, Dictionary<string, bool> permissions) =>
        session.PutAsync($"/api/v1/dashboard/permissions/roles/{role}", new { permissions });

    private Task<Resp> SetMemberAsync(Session session, Guid userId, Dictionary<string, bool?> permissions) =>
        session.PutAsync($"/api/v1/dashboard/permissions/members/{userId}", new { permissions });

    private static string[] Keys(Resp response)
    {
        Assert.Equal(200, response.StatusCode);
        return response.Body.EnumerateArray().Select(k => k.GetString()!).ToArray();
    }

    // The patient the records are written for: the clinic sees a patient it has an appointment with.
    private async Task<Guid> PatientAsync()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        _patient = patient.User!.Id;
        return _patient;
    }

    private Task<Resp> AccessLogAsync(Session session) =>
        session.GetAsync($"/api/v1/dashboard/patients/{_patient}/access-log");

    private Guid _patient;

    private Task<Resp> WriteEntryAsync(Session session, Guid userId) =>
        session.PostAsync(
            $"/api/v1/dashboard/patients/{userId}/records",
            new { kind = "Note", title = "Seen", visibleToPatient = true });

    private Task<Resp> WriteToothAsync(Session session, Guid userId) =>
        session.PostAsync($"/api/v1/dashboard/patients/{userId}/chart", new { tooth = 11, condition = "Caries" });

    private Task<Resp> ReadChartAsync(Session session, Guid userId) =>
        session.GetAsync($"/api/v1/dashboard/patients/{userId}/chart");

    private Task<List<ClinicAuditEntry>> AuditAsync() =>
        World.WithDbAsync(d => d.ClinicAuditLog
            .Where(a => a.Entity == ClinicAudit.RolePermissionEntity || a.Entity == ClinicAudit.MemberPermissionEntity)
            .ToListAsync());

    private Task<int> MemberRowsAsync(Guid userId) =>
        World.WithDbAsync(d => d.MembershipPermissions
            .CountAsync(p => d.Memberships.Any(m => m.Id == p.MembershipId && m.UserId == userId)));

    // The rows of this test's own clinic: the shared database carries the rows other tests set.
    private Task<int> RoleRowsAsync() => World.WithDbAsync(d => d.ClinicRolePermissions.CountAsync(r => r.ClinicId == Clinic.Id));

    // Set the way the console sets it: on the membership row, not in the token.
    private Task SetAdminAsync(Guid userId, bool isAdmin) => SetAsync(async d =>
    {
        var membership = await d.Memberships.FirstAsync(m => m.UserId == userId && m.ClinicId == Clinic.Id);
        membership.IsClinicAdmin = isAdmin;
        await d.SaveChangesAsync();
    });

    [Fact]
    public async Task The_defaults_are_the_rules_the_clinic_runs_on_today()
    {
        Enable(FeatureKeys.PatientRecords);

        var staff = Keys(await Staff.GetAsync("/api/v1/dashboard/permissions/me"));
        Assert.Contains(PermissionKeys.PatientsView, staff);
        Assert.DoesNotContain(PermissionKeys.RecordsWrite, staff);
        Assert.DoesNotContain(PermissionKeys.ChartEdit, staff);
        Assert.Contains(PermissionKeys.ChartView, staff);
        Assert.DoesNotContain(PermissionKeys.AccessLogView, staff);

        var doctor = Keys(await DoctorSession.GetAsync("/api/v1/dashboard/permissions/me"));
        Assert.Contains(PermissionKeys.RecordsWrite, doctor);
        Assert.Contains(PermissionKeys.ChartEdit, doctor);
        Assert.DoesNotContain(PermissionKeys.AccessLogView, doctor);

        // The admin holds every permission before he sets anything, except the ones he was never allowed: writing in the
        // medical file stays the doctor's work (Ahmed, Dec 13, 2026), and so does recording a tooth in its chart
        // (Ahmed, Dec 21, 2026).
        var admin = Keys(await ClinicAdmin.GetAsync("/api/v1/dashboard/permissions/me"));
        Assert.Equal(PermissionCatalog.AdminFloor().Count, admin.Length);
        Assert.DoesNotContain(PermissionKeys.RecordsWrite, admin);
        Assert.DoesNotContain(PermissionKeys.ChartEdit, admin);
    }

    // The switch locks the API before any permission is asked (Ahmed, Dec 14, 2026, D-11): an endpoint of a feature that
    // is off answers FEATURE_DISABLED even to a member the matrix refuses, so the caller is told the right reason.
    [Fact]
    public async Task A_feature_that_is_off_answers_before_the_permission()
    {
        // patientRecords is off in the template config and reception holds no row either way, so the switch is what
        // must answer.
        var refused = await Staff.GetAsync("/api/v1/dashboard/patients");
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal(ErrorCodes.FeatureDisabled, refused.Code);
    }

    [Fact]
    public async Task A_role_row_narrows_the_role_and_leaves_the_admin_alone()
    {
        await PatientAsync();
        Enable(FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await Staff.GetAsync("/api/v1/dashboard/patients")).StatusCode);

        var set = await SetRoleAsync(ClinicAdmin, "ClinicStaff", new() { [PermissionKeys.PatientsView] = false });
        Assert.Equal(200, set.StatusCode);

        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/patients")).StatusCode);
        // The admin floor is not a role row: the clinic's owner still opens the list.
        Assert.Equal(200, (await ClinicAdmin.GetAsync("/api/v1/dashboard/patients")).StatusCode);
    }

    [Fact]
    public async Task A_member_row_widens_that_one_person_and_nobody_else()
    {
        var patient = await PatientAsync();
        Enable(FeatureKeys.CustomPermissions);

        // The access log is nobody's by default, and one member's row is what opens it for him.
        var second = await World.LoginAsync(await World.NewStaffAsync(Clinic));
        Assert.Equal(403, (await AccessLogAsync(second)).StatusCode);

        var set = await SetMemberAsync(ClinicAdmin, second.User!.Id, new() { [PermissionKeys.AccessLogView] = true });
        Assert.Equal(200, set.StatusCode);

        Assert.Equal(200, (await AccessLogAsync(second)).StatusCode);
        // The other reception member follows the role, not his colleague's row.
        Assert.Equal(403, (await AccessLogAsync(Staff)).StatusCode);
    }

    // Ahmed, Dec 19, 2026: writing in the medical file is a doctor's key. The owner gives it to a doctor, never to
    // reception, on the member row or on the role row.
    [Fact]
    public async Task Writing_in_the_medical_file_is_never_given_to_reception()
    {
        var patient = await PatientAsync();
        Enable(FeatureKeys.CustomPermissions);

        var second = await World.LoginAsync(await World.NewStaffAsync(Clinic));
        var onMember = await SetMemberAsync(ClinicAdmin, second.User!.Id, new() { [PermissionKeys.RecordsWrite] = true });
        Assert.Equal(422, onMember.StatusCode);
        Assert.Equal(403, (await WriteEntryAsync(second, patient)).StatusCode);

        var onRole = await SetRoleAsync(ClinicAdmin, "ClinicStaff", new() { [PermissionKeys.RecordsWrite] = true });
        Assert.Equal(422, onRole.StatusCode);

        // A doctor's row is the doctor's own work, so the same key there is accepted and lands.
        var set = await SetMemberAsync(ClinicAdmin, Doctor.UserId, new() { [PermissionKeys.RecordsWrite] = true });
        Assert.Equal(200, set.StatusCode);
        Assert.Equal(201, (await WriteEntryAsync(DoctorSession, patient)).StatusCode);
    }

    // Ahmed, Dec 21, 2026: the dental chart is part of the patient's medical record, so recording a tooth is a doctor's
    // key as well - refused on reception's member row and on the role row, while opening the chart stays open to it.
    [Fact]
    public async Task Recording_a_tooth_is_never_given_to_reception()
    {
        var patient = await PatientAsync();
        Enable(FeatureKeys.CustomPermissions);

        var second = await World.LoginAsync(await World.NewStaffAsync(Clinic));
        var onMember = await SetMemberAsync(ClinicAdmin, second.User!.Id, new() { [PermissionKeys.ChartEdit] = true });
        Assert.Equal(422, onMember.StatusCode);
        Assert.Equal(403, (await WriteToothAsync(second, patient)).StatusCode);
        Assert.Equal(200, (await ReadChartAsync(second, patient)).StatusCode);

        var onRole = await SetRoleAsync(ClinicAdmin, "ClinicStaff", new() { [PermissionKeys.ChartEdit] = true });
        Assert.Equal(422, onRole.StatusCode);

        // A doctor's row is the doctor's own work, so the same key there is accepted and lands.
        var set = await SetMemberAsync(ClinicAdmin, Doctor.UserId, new() { [PermissionKeys.ChartEdit] = true });
        Assert.Equal(200, set.StatusCode);
        Assert.Equal(201, (await WriteToothAsync(DoctorSession, patient)).StatusCode);
    }

    // Ahmed, Dec 19, 2026: the admin is his floor plus his role's own permissions, so the doctor who owns the clinic
    // writes in the medical file like any other doctor.
    [Fact]
    public async Task The_doctor_who_owns_the_clinic_writes_in_the_medical_file()
    {
        var patient = await PatientAsync();
        Enable(FeatureKeys.CustomPermissions);
        await SetAdminAsync(Doctor.UserId, true);

        var keys = Keys(await DoctorSession.GetAsync("/api/v1/dashboard/permissions/me"));
        Assert.Contains(PermissionKeys.RecordsWrite, keys);
        Assert.Contains(PermissionKeys.TeamView, keys);

        Assert.Equal(201, (await WriteEntryAsync(DoctorSession, patient)).StatusCode);
    }

    [Fact]
    public async Task An_admin_cannot_be_narrowed()
    {
        await PatientAsync();
        Enable(FeatureKeys.CustomPermissions);

        var set = await SetMemberAsync(ClinicAdmin, ClinicAdmin.User!.Id, new()
        {
            [PermissionKeys.PatientsView] = false,
            [PermissionKeys.TeamView] = false,
        });
        Assert.Equal(200, set.StatusCode);

        var keys = Keys(await ClinicAdmin.GetAsync("/api/v1/dashboard/permissions/me"));
        Assert.Contains(PermissionKeys.PatientsView, keys);
        Assert.Contains(PermissionKeys.TeamView, keys);
        Assert.Equal(200, (await ClinicAdmin.GetAsync("/api/v1/dashboard/patients")).StatusCode);
        Assert.Equal(0, await MemberRowsAsync(ClinicAdmin.User.Id));
    }

    // The case he asked for: a doctor who owns his clinic keeps every admin right, whatever the matrix says about him.
    [Fact]
    public async Task The_doctor_who_owns_the_clinic_keeps_his_admin_rights()
    {
        await PatientAsync();
        Enable(FeatureKeys.TeamManagement, FeatureKeys.CustomPermissions);
        await SetAdminAsync(Doctor.UserId, true);
        Assert.Equal(200, (await DoctorSession.GetAsync("/api/v1/dashboard/staff")).StatusCode);

        var set = await SetMemberAsync(ClinicAdmin, Doctor.UserId, new()
        {
            [PermissionKeys.TeamView] = false,
            [PermissionKeys.PatientsView] = false,
            [PermissionKeys.PaymentsRefund] = false,
        });
        Assert.Equal(200, set.StatusCode);

        var keys = Keys(await DoctorSession.GetAsync("/api/v1/dashboard/permissions/me"));
        Assert.Contains(PermissionKeys.TeamView, keys);
        Assert.Contains(PermissionKeys.PatientsView, keys);
        Assert.Contains(PermissionKeys.PaymentsRefund, keys);
        Assert.Equal(200, (await DoctorSession.GetAsync("/api/v1/dashboard/staff")).StatusCode);
        Assert.Equal(0, await MemberRowsAsync(Doctor.UserId));
    }

    [Fact]
    public async Task Every_change_is_written_to_the_clinic_audit_log()
    {
        Enable(FeatureKeys.CustomPermissions);

        Assert.Equal(200, (await SetRoleAsync(ClinicAdmin, "Doctor", new() { [PermissionKeys.PaymentsRefund] = true })).StatusCode);
        Assert.Equal(200, (await SetMemberAsync(ClinicAdmin, Staff.User!.Id, new() { [PermissionKeys.PatientsView] = false })).StatusCode);

        var rows = await AuditAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Entity == ClinicAudit.RolePermissionEntity && r.ActorUserId == ClinicAdmin.User!.Id);
        Assert.Contains(rows, r => r.Entity == ClinicAudit.MemberPermissionEntity && r.EntityId == Staff.User.Id);
    }

    [Fact]
    public async Task Turning_the_switch_off_puts_every_role_back_on_its_default()
    {
        await PatientAsync();
        Enable(FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await SetRoleAsync(ClinicAdmin, "ClinicStaff", new() { [PermissionKeys.PatientsView] = false })).StatusCode);
        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/patients")).StatusCode);

        // The rows stay in the table; the switch decides whether they are read at all.
        Disable(FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await Staff.GetAsync("/api/v1/dashboard/patients")).StatusCode);
    }

    [Fact]
    public async Task A_role_set_back_to_its_default_keeps_no_row()
    {
        Enable(FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await SetRoleAsync(ClinicAdmin, "ClinicStaff", new() { [PermissionKeys.PatientsView] = false })).StatusCode);
        Assert.Equal(1, await RoleRowsAsync());

        Assert.Equal(200, (await SetRoleAsync(ClinicAdmin, "ClinicStaff", new() { [PermissionKeys.PatientsView] = true })).StatusCode);
        Assert.Equal(0, await RoleRowsAsync());
    }

    [Fact]
    public async Task The_matrix_is_the_admins_and_everyone_reads_his_own()
    {
        Enable(FeatureKeys.CustomPermissions);

        Assert.Equal(200, (await ClinicAdmin.GetAsync("/api/v1/dashboard/permissions")).StatusCode);
        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/permissions")).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync("/api/v1/dashboard/permissions/me")).StatusCode);

        // Setting the matrix is the admin's too.
        Assert.Equal(403, (await SetRoleAsync(Staff, "ClinicStaff", new() { [PermissionKeys.PatientsView] = false })).StatusCode);
    }

    [Fact]
    public async Task An_unknown_permission_and_a_role_that_is_not_a_role_are_refused()
    {
        Enable(FeatureKeys.CustomPermissions);

        var unknown = await SetRoleAsync(ClinicAdmin, "ClinicStaff", new() { ["patients.deleteEverything"] = true });
        Assert.Equal(422, unknown.StatusCode);
        Assert.Equal(ErrorCodes.ValidationFailed, unknown.Code);

        var admin = await SetRoleAsync(ClinicAdmin, "PlatformAdmin", new() { [PermissionKeys.PatientsView] = false });
        Assert.Equal(422, admin.StatusCode);
    }
}
