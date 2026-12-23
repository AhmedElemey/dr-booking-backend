using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// The clinic-admin flag: the platform super admin grants it on staff accounts, and login reports it
// so sensitive corrections (status correction with refunds) can be limited to clinic admins later.
public class AdminClinicAdminTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<Session> AdminAsync() => await World.LoginAsync(await World.NewAdminAsync());

    [Fact]
    public async Task The_super_admin_can_create_staff_as_clinic_admin_and_the_flag_defaults_off()
    {
        var admin = await AdminAsync();

        var flagged = await admin.PostAsync($"/api/v1/admin/clinics/{Clinic.Id}/users", new { phone = "+201000000301", fullName = "Manager", role = "ClinicStaff", isAdmin = true });
        Assert.Equal(201, flagged.StatusCode);
        Assert.True(flagged["isAdmin"].GetBoolean());
        Assert.True(await World.WithDbAsync(d => d.ClinicStaff.Where(s => s.User!.Phone == "+201000000301").Select(s => s.IsAdmin).FirstAsync()));

        var plain = await admin.PostAsync($"/api/v1/admin/clinics/{Clinic.Id}/users", new { phone = "+201000000302", fullName = "Reception", role = "ClinicStaff" });
        Assert.Equal(201, plain.StatusCode);
        Assert.False(plain["isAdmin"].GetBoolean());
    }

    // Found on the deployed test build: the console added a doctor and the row it showed had a null specialty, because
    // the answer to the create carried no specialty at all. The page reads the doctor it just added from that answer.
    [Fact]
    public async Task Adding_a_doctor_answers_with_the_specialty_it_was_given()
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());

        var created = await admin.PostAsync($"/api/v1/admin/clinics/{Clinic.Id}/users", new
        {
            phone = "+201000000321",
            fullName = "Dr Hala",
            role = "Doctor",
            nameAr = "هالة",
            nameEn = "Hala",
            specialtyId = ReferenceData.GeneralDentistryId,
        });

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(ReferenceData.GeneralDentistryId, Guid.Parse(created["specialtyId"].GetString()!));
        Assert.Equal(
            ReferenceData.GeneralDentistryId,
            await World.WithDbAsync(d => d.Doctors.Where(x => x.User!.Phone == "+201000000321").Select(x => x.SpecialtyId).FirstAsync()));
    }

    // The flag is the membership's, not the role's (#132): the doctor who owns a clinic carries it on his Doctor membership,
    // so the console can create him as the admin and can promote and demote him afterwards.
    [Fact]
    public async Task The_admin_flag_can_be_set_on_a_doctor_membership()
    {
        var admin = await AdminAsync();

        var create = await admin.PostAsync($"/api/v1/admin/clinics/{Clinic.Id}/users", new { phone = "+201000000303", fullName = "Doc", role = "Doctor", nameAr = "د", nameEn = "D", specialtyId = ReferenceData.GeneralDentistryId, isAdmin = true });
        Assert.Equal(201, create.StatusCode);
        Assert.True(create["isAdmin"].GetBoolean());
        Assert.True(await World.WithDbAsync(d => d.Memberships.Where(m => m.User!.Phone == "+201000000303").Select(m => m.IsClinicAdmin).FirstAsync()));

        var toggle = await admin.PatchAsync($"/api/v1/admin/users/{Doctor.UserId}/admin", new { isAdmin = true });
        Assert.Equal(200, toggle.StatusCode);
        Assert.True(toggle["isAdmin"].GetBoolean());

        // The console reads the row it just changed from this answer, so it carries the doctor and his specialty the way
        // a create and a deactivate do; an empty pair made a doctor's row look like a plain member (B20, Dec 23, 2026).
        Assert.Equal(Doctor.Id, toggle["doctorId"].GetGuid());
        Assert.Equal(Doctor.SpecialtyId, toggle["specialtyId"].GetGuid());
        Assert.True(await World.WithDbAsync(d => d.Memberships.Where(m => m.UserId == Doctor.UserId && m.ClinicId == Clinic.Id).Select(m => m.IsClinicAdmin).FirstAsync()));
    }

    [Fact]
    public async Task The_admin_flag_toggles_and_login_reports_it()
    {
        var admin = await AdminAsync();
        var staffUser = await World.NewStaffAsync(Clinic);

        var on = await admin.PatchAsync($"/api/v1/admin/users/{staffUser.Id}/admin", new { isAdmin = true });
        Assert.Equal(200, on.StatusCode);
        Assert.True(on["isAdmin"].GetBoolean());
        Assert.True(await World.WithDbAsync(d => d.ClinicStaff.Where(s => s.UserId == staffUser.Id).Select(s => s.IsAdmin).FirstAsync()));

        var login = await World.Anonymous().PostAsync("/api/v1/auth/otp/verify", new { phone = staffUser.Phone, code = MoonlightApiFactory.FixedOtp });
        Assert.Equal(200, login.StatusCode);
        Assert.True(login["user"].GetProperty("isClinicAdmin").GetBoolean());

        var off = await admin.PatchAsync($"/api/v1/admin/users/{staffUser.Id}/admin", new { isAdmin = false });
        Assert.False(off["isAdmin"].GetBoolean());
        var relogin = await World.Anonymous().PostAsync("/api/v1/auth/otp/verify", new { phone = staffUser.Phone, code = MoonlightApiFactory.FixedOtp });
        Assert.False(relogin["user"].GetProperty("isClinicAdmin").GetBoolean());
    }

    [Fact]
    public async Task The_admin_toggle_is_platform_admin_only_and_404s_for_unknown_users()
    {
        var admin = await AdminAsync();
        Assert.Equal(404, (await admin.PatchAsync($"/api/v1/admin/users/{Guid.NewGuid()}/admin", new { isAdmin = true })).StatusCode);
        // The admin surface answers to the console scheme only: a clinic token is no credential there.
        Assert.Equal(401, (await Staff.PatchAsync($"/api/v1/admin/users/{Doctor.UserId}/admin", new { isAdmin = true })).StatusCode);
        var patient = await World.NewPatientAsync();
        Assert.Equal(401, (await patient.PatchAsync($"/api/v1/admin/users/{Doctor.UserId}/admin", new { isAdmin = true })).StatusCode);
    }

    // The console lists a clinic's members from this: everyone who holds a membership there, not only the people added in
    // this session, with the role they hold, the account's name and phone, whether it is active, and the admin flag.
    [Fact]
    public async Task The_clinic_members_list_reports_every_member_with_their_role_and_flag()
    {
        var admin = await AdminAsync();
        var member = await World.NewStaffAsync(Clinic);
        var flagged = await World.NewStaffAsync(Clinic, isAdmin: true);

        var all = (await admin.GetAsync($"/api/v1/admin/clinics/{Clinic.Id}/users?pageSize=50"))["items"].EnumerateArray().ToList();

        var doctor = Assert.Single(all.Where(m => m.GetProperty("role").GetString() == "Doctor"));
        Assert.NotEqual(Guid.Empty, doctor.GetProperty("doctorId").GetGuid());

        var adminRow = Assert.Single(all.Where(m => m.GetProperty("userId").GetGuid() == flagged.Id));
        Assert.True(adminRow.GetProperty("isClinicAdmin").GetBoolean());
        Assert.Equal(flagged.Phone, adminRow.GetProperty("phone").GetString());
        Assert.True(adminRow.GetProperty("isActive").GetBoolean());

        Assert.Contains(all, m => m.GetProperty("userId").GetGuid() == member.Id);
        Assert.All(all, m => Assert.False(string.IsNullOrWhiteSpace(m.GetProperty("phone").GetString())));
    }

    [Fact]
    public async Task The_clinic_members_list_is_paged_and_404s_for_an_unknown_clinic()
    {
        var admin = await AdminAsync();
        var total = (await admin.GetAsync($"/api/v1/admin/clinics/{Clinic.Id}/users?pageSize=50"))["totalCount"].GetInt32();
        Assert.True(total >= 3, "the clinic has a doctor, a receptionist and an admin");

        var first = await admin.GetAsync($"/api/v1/admin/clinics/{Clinic.Id}/users?page=1&pageSize=2");
        Assert.Equal(200, first.StatusCode);
        Assert.Equal(2, first["items"].GetArrayLength());
        Assert.Equal(1, first["page"].GetInt32());
        Assert.Equal(total, first["totalCount"].GetInt32());

        var lastPage = (total + 1) / 2;
        var last = await admin.GetAsync($"/api/v1/admin/clinics/{Clinic.Id}/users?page={lastPage}&pageSize=2");
        Assert.Equal(total - (lastPage - 1) * 2, last["items"].GetArrayLength());

        var filtered = await admin.GetAsync($"/api/v1/admin/clinics/{Clinic.Id}/users?q={Uri.EscapeDataString(Staff.User!.Phone)}");
        Assert.Equal(1, filtered["totalCount"].GetInt32());

        Assert.Equal(404, (await admin.GetAsync($"/api/v1/admin/clinics/{Guid.NewGuid()}/users")).StatusCode);
    }

    // The phone is stored normalized (+20...), and reception types it the local way (010...). The search normalizes what it
    // is given the same way the create path does, so either form finds the member.
    [Fact]
    public async Task The_clinic_members_search_finds_a_local_phone_number()
    {
        var admin = await AdminAsync();
        var stored = Staff.User!.Phone;
        Assert.StartsWith("+20", stored);
        var local = "0" + stored[3..];

        var byLocal = await admin.GetAsync($"/api/v1/admin/clinics/{Clinic.Id}/users?q={Uri.EscapeDataString(local)}");
        Assert.Equal(200, byLocal.StatusCode);
        Assert.Equal(1, byLocal["totalCount"].GetInt32());
        Assert.Equal(stored, byLocal["items"][0].GetProperty("phone").GetString());

        var byStored = await admin.GetAsync($"/api/v1/admin/clinics/{Clinic.Id}/users?q={Uri.EscapeDataString(stored)}");
        Assert.Equal(1, byStored["totalCount"].GetInt32());
    }

    // The route answers to the console's scheme and nothing else: a clinic admin's own token is not a credential here.
    [Fact]
    public async Task A_clinic_admin_token_is_refused_on_the_members_route()
    {
        Assert.Equal(401, (await ClinicAdmin.GetAsync($"/api/v1/admin/clinics/{Clinic.Id}/users")).StatusCode);
        Assert.Equal(401, (await DoctorSession.GetAsync($"/api/v1/admin/clinics/{Clinic.Id}/users")).StatusCode);
    }
}
