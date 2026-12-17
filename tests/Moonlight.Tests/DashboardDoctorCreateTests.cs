using System.Globalization;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// Item 14: a clinic admin adds doctors to his own clinic from the dashboard, without the console. The clinic is the
// session's, so the same request can never reach another clinic; a number that already belongs to a doctor joins this
// clinic as a membership; a new doctor starts unpublished and the admin publishes him.
public sealed class DashboardDoctorCreateTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Route = "/api/v1/dashboard/doctors";

    // A real Egyptian mobile shape, because the endpoint normalizes the number the way the app and the console do. It is
    // built from a fresh Guid rather than a shared counter: a counter read by tests running at the same moment handed
    // two of them the same number, and the second insert died on ix_users_phone.
    private static string NewMobile() =>
        "+2010" + (BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) % 100_000_000u).ToString("D8", CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> Body(string phone, Guid? specialtyId = null, string nameAr = "دكتور أحمد سامي", decimal? fee = 250m) => new()
    {
        ["phone"] = phone,
        ["nameAr"] = nameAr,
        ["specialtyId"] = specialtyId ?? ReferenceData.InternalMedicineId,
        ["consultationFeeEgp"] = fee,
    };

    [Fact]
    public async Task A_clinic_admin_adds_a_doctor_and_publishes_him_himself()
    {
        var phone = NewMobile();

        var created = await ClinicAdmin.PostAsync(Route, Body(phone));

        Assert.Equal(201, created.StatusCode);
        var id = created.Id;
        Assert.Equal(Clinic.Id, created["clinicId"].GetGuid());
        Assert.Equal(ReferenceData.InternalMedicineId, created["specialtyId"].GetGuid());
        Assert.Equal(250m, created["consultationFeeEgp"].GetDecimal());
        // A doctor typed into the dashboard is on the team but not on the public site yet.
        Assert.False(created["isPublished"].GetBoolean());

        var (doctor, user, membership, audit) = await World.WithDbAsync(async d => (
            await d.Doctors.AsNoTracking().FirstAsync(x => x.Id == id),
            await d.Users.AsNoTracking().FirstAsync(u => u.Id == created["userId"].GetGuid()),
            await d.Memberships.AsNoTracking().FirstAsync(m => m.UserId == created["userId"].GetGuid() && m.ClinicId == Clinic.Id),
            await d.ClinicAuditLog.AsNoTracking().FirstAsync(a => a.EntityId == id && a.Action == "doctor.created")));

        Assert.Equal(Clinic.Id, doctor.ClinicId);
        Assert.False(doctor.IsPublished);
        Assert.Equal("دكتور أحمد سامي", doctor.NameAr);
        // One name field on the dashboard: the same name stands for both languages until the editor fills the other in.
        Assert.Equal("دكتور أحمد سامي", doctor.NameEn);
        Assert.False(string.IsNullOrWhiteSpace(doctor.Slug));
        Assert.Equal(UserRole.Doctor, user.Role);
        Assert.Equal(phone, user.Phone);
        Assert.Equal(UserRole.Doctor, membership.Role);
        Assert.False(membership.IsClinicAdmin);
        Assert.Equal(Clinic.Id, audit.ClinicId);

        // The doctors screen shows him straight away, as unpublished.
        var list = await ClinicAdmin.GetAsync(Route);
        Assert.Equal(200, list.StatusCode);
        Assert.Contains(list.Body.EnumerateArray(), d => d.GetProperty("id").GetGuid() == id);

        // Not on the public site until the admin publishes him, which he does from the same screen.
        var publicBefore = await ClinicAdmin.GetAsync($"/api/v1/doctors/{id}");
        Assert.Equal(404, publicBefore.StatusCode);

        var published = await ClinicAdmin.PutAsync($"{Route}/{id}", new
        {
            nameAr = "دكتور أحمد سامي",
            nameEn = "Dr Ahmed Samy",
            specialtyId = ReferenceData.InternalMedicineId,
            isPublished = true,
        });

        Assert.Equal(200, published.StatusCode);
        Assert.True(published["isPublished"].GetBoolean());
        var publicAfter = await ClinicAdmin.GetAsync($"/api/v1/doctors/{id}");
        Assert.Equal(200, publicAfter.StatusCode);
    }

    [Fact]
    public async Task A_number_that_already_belongs_to_a_doctor_joins_this_clinic_without_a_new_account()
    {
        var otherClinic = await World.NewClinicAsync("Other clinic");
        var elsewhere = await World.NewDoctorAsync(otherClinic, "Dr Elsewhere", published: true);
        var phone = NewMobile();
        await World.WithDbAsync(async d =>
        {
            var user = await d.Users.FirstAsync(u => u.Id == elsewhere.UserId);
            user.Phone = phone;
            await d.SaveChangesAsync();
            return 0;
        });

        var created = await ClinicAdmin.PostAsync(Route, Body(phone, nameAr: "دكتور في عيادتنا"));

        Assert.Equal(201, created.StatusCode);
        Assert.NotEqual(elsewhere.Id, created.Id);
        Assert.Equal(Clinic.Id, created["clinicId"].GetGuid());
        Assert.False(created["isPublished"].GetBoolean());

        var (accounts, hisOtherRow, memberships) = await World.WithDbAsync(async d => (
            await d.Users.CountAsync(u => u.Phone == phone),
            await d.Doctors.AsNoTracking().FirstAsync(x => x.Id == elsewhere.Id),
            await d.Memberships.CountAsync(m => m.UserId == elsewhere.UserId)));

        // One person, one account, and the clinic he already works at is exactly as he left it.
        Assert.Equal(1, accounts);
        Assert.Equal("Dr Elsewhere", hisOtherRow.NameEn);
        Assert.True(hisOtherRow.IsPublished);
        Assert.Equal(otherClinic.Id, hisOtherRow.ClinicId);
        Assert.Equal(ReferenceData.GeneralDentistryId, hisOtherRow.SpecialtyId);
        Assert.Equal(2, memberships);
    }

    [Fact]
    public async Task An_existing_doctor_joins_a_second_clinic_under_the_name_his_first_row_already_holds()
    {
        // He works at another clinic under his own name, and his row there carries the plain address a free name gets.
        // That is the address this clinic's new row would take if the check looked only at this clinic's doctors, so the
        // unique address would reach the admin as MEMBERSHIP_EXISTS for a membership he does not have.
        var otherClinic = await World.NewClinicAsync("His first clinic");
        var elsewhere = await World.NewDoctorAsync(otherClinic, "Dr Amr Hassan");
        var phone = NewMobile();
        await World.WithDbAsync(async d =>
        {
            var user = await d.Users.FirstAsync(u => u.Id == elsewhere.UserId);
            user.Phone = phone;
            var row = await d.Doctors.FirstAsync(x => x.Id == elsewhere.Id);
            row.Slug = "dr-amr-hassan";
            await d.SaveChangesAsync();
            return 0;
        });

        var created = await ClinicAdmin.PostAsync(Route, Body(phone, nameAr: "Dr Amr Hassan"));

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(elsewhere.UserId, created["userId"].GetGuid());
        Assert.NotEqual(elsewhere.Id, created.Id);
        Assert.NotEqual("dr-amr-hassan", created["slug"].GetString());
        Assert.StartsWith("dr-amr-hassan", created["slug"].GetString());

        // One person, two rows, and the clinic he already worked at is exactly as he left it.
        var first = await World.WithDbAsync(d => d.Doctors.AsNoTracking().FirstAsync(x => x.Id == elsewhere.Id));
        Assert.Equal(otherClinic.Id, first.ClinicId);
        Assert.Equal("dr-amr-hassan", first.Slug);
        Assert.Equal(2, await World.WithDbAsync(d => d.Doctors.CountAsync(x => x.UserId == elsewhere.UserId)));
    }

    [Fact]
    public async Task The_same_name_in_two_clinics_is_two_doctors_with_two_addresses()
    {
        // A name is neither a membership nor an address: another clinic's doctor with the same name does not stop this
        // clinic from adding its own, and both rows are reachable on the site under an address each.
        var otherClinic = await World.NewClinicAsync("Namesake clinic");
        var namesake = await World.NewDoctorAsync(otherClinic, "Dr Same Name");
        await World.WithDbAsync(async d =>
        {
            var row = await d.Doctors.FirstAsync(x => x.Id == namesake.Id);
            row.Slug = "dr-same-name";
            await d.SaveChangesAsync();
            return 0;
        });

        var created = await ClinicAdmin.PostAsync(Route, Body(NewMobile(), nameAr: "Dr Same Name"));

        Assert.Equal(201, created.StatusCode);
        Assert.NotEqual(namesake.Id, created.Id);
        Assert.NotEqual(namesake.UserId, created["userId"].GetGuid());
        Assert.NotEqual("dr-same-name", created["slug"].GetString());
        Assert.StartsWith("dr-same-name", created["slug"].GetString());

        var rows = await World.WithDbAsync(d => d.Doctors.AsNoTracking()
            .Where(x => x.NameEn == "Dr Same Name")
            .Select(x => new { x.Id, x.ClinicId, x.Slug })
            .ToListAsync());
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, rows.Select(x => x.Slug).Distinct().Count());
        Assert.Contains(rows, x => x.Id == namesake.Id && x.ClinicId == otherClinic.Id && x.Slug == "dr-same-name");
        Assert.Contains(rows, x => x.Id == created.Id && x.ClinicId == Clinic.Id);
    }

    [Fact]
    public async Task Reception_and_a_doctor_who_does_not_administer_the_clinic_are_refused_and_write_nothing()
    {
        var before = await World.WithDbAsync(d => d.Doctors.CountAsync(x => x.ClinicId == Clinic.Id));

        var reception = await Staff.PostAsync(Route, Body(NewMobile()));
        var doctor = await DoctorSession.PostAsync(Route, Body(NewMobile()));

        Assert.Equal(403, reception.StatusCode);
        Assert.Equal(403, doctor.StatusCode);
        Assert.Equal(before, await World.WithDbAsync(d => d.Doctors.CountAsync(x => x.ClinicId == Clinic.Id)));
    }

    [Fact]
    public async Task The_doctor_who_administers_the_clinic_adds_doctors_too()
    {
        await World.WithDbAsync(async d =>
        {
            var membership = await d.Memberships.FirstAsync(m => m.UserId == Doctor.UserId && m.ClinicId == Clinic.Id);
            membership.IsClinicAdmin = true;
            await d.SaveChangesAsync();
            return 0;
        });

        var created = await DoctorSession.PostAsync(Route, Body(NewMobile()));

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(Clinic.Id, created["clinicId"].GetGuid());
    }

    [Fact]
    public async Task A_clinicId_in_the_body_is_ignored_and_the_doctor_lands_in_the_callers_clinic()
    {
        var otherClinic = await World.NewClinicAsync("Untouchable clinic");
        var otherDoctorsBefore = await World.WithDbAsync(d => d.Doctors.CountAsync(x => x.ClinicId == otherClinic.Id));

        var body = Body(NewMobile());
        body["clinicId"] = otherClinic.Id;
        var created = await ClinicAdmin.PostAsync(Route, body);

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(Clinic.Id, created["clinicId"].GetGuid());
        Assert.Equal(otherDoctorsBefore, await World.WithDbAsync(d => d.Doctors.CountAsync(x => x.ClinicId == otherClinic.Id)));
    }

    [Fact]
    public async Task A_patient_number_is_not_turned_into_a_doctor_and_a_second_add_of_the_same_number_is_refused()
    {
        var patient = await World.NewPatientAsync();
        var patientPhone = NewMobile();
        await World.WithDbAsync(async d =>
        {
            var user = await d.Users.FirstAsync(u => u.Id == patient.User!.Id);
            user.Phone = patientPhone;
            await d.SaveChangesAsync();
            return 0;
        });

        var patientRefused = await ClinicAdmin.PostAsync(Route, Body(patientPhone));
        Assert.Equal(409, patientRefused.StatusCode);
        Assert.Equal("PHONE_IN_USE", patientRefused.Code);
        Assert.Equal(UserRole.Patient, await World.WithDbAsync(d => d.Users.Where(u => u.Phone == patientPhone).Select(u => u.Role).FirstAsync()));

        var phone = NewMobile();
        var first = await ClinicAdmin.PostAsync(Route, Body(phone));
        Assert.Equal(201, first.StatusCode);
        var again = await ClinicAdmin.PostAsync(Route, Body(phone));
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("MEMBERSHIP_EXISTS", again.Code);
    }

    [Fact]
    public async Task Staff_numbers_and_bad_bodies_are_refused()
    {
        var staffPhone = NewMobile();
        await World.WithDbAsync(async d =>
        {
            var user = await d.Users.FirstAsync(u => u.Id == Staff.User!.Id);
            user.Phone = staffPhone;
            await d.SaveChangesAsync();
            return 0;
        });

        var staffRefused = await ClinicAdmin.PostAsync(Route, Body(staffPhone));
        Assert.Equal(409, staffRefused.StatusCode);
        Assert.Equal("PHONE_IN_USE", staffRefused.Code);

        var unknownSpecialty = await ClinicAdmin.PostAsync(Route, Body(NewMobile(), Guid.NewGuid()));
        Assert.Equal(400, unknownSpecialty.StatusCode);

        var badPhone = await ClinicAdmin.PostAsync(Route, Body("123"));
        Assert.Equal(400, badPhone.StatusCode);

        var digitsOnlyName = await ClinicAdmin.PostAsync(Route, Body(NewMobile(), nameAr: "01012345678"));
        Assert.Equal(400, digitsOnlyName.StatusCode);

        var negativeFee = await ClinicAdmin.PostAsync(Route, Body(NewMobile(), fee: -1m));
        Assert.Equal(400, negativeFee.StatusCode);
    }

    [Fact]
    public async Task A_doctor_the_clinic_took_off_comes_back_with_his_old_row()
    {
        var phone = NewMobile();
        var first = await ClinicAdmin.PostAsync(Route, Body(phone));
        Assert.Equal(201, first.StatusCode);
        var doctorId = first.Id;
        var userId = first["userId"].GetGuid();
        var slug = first["slug"].GetString();

        // The clinic takes him off the team the way the team screen does it: the membership goes, the doctor row stays and
        // stops being published. Written straight to the database so the test is about adding him back, not about the
        // team screen's own switch.
        await World.WithDbAsync(async d =>
        {
            var membership = await d.Memberships.FirstAsync(m => m.UserId == userId && m.ClinicId == Clinic.Id);
            d.Memberships.Remove(membership);
            var row = await d.Doctors.FirstAsync(x => x.Id == doctorId);
            row.IsPublished = false;
            await d.SaveChangesAsync();
            return 0;
        });

        // Adding him back is not a second doctor for the same person: his old row comes back with his services, his
        // visits and his public address, and the membership is made again.
        var again = await ClinicAdmin.PostAsync(Route, Body(phone, nameAr: "دكتور أحمد سامي"));

        Assert.Equal(201, again.StatusCode);
        Assert.Equal(doctorId, again.Id);
        Assert.Equal(slug, again["slug"].GetString());
        Assert.False(again["isPublished"].GetBoolean());

        var (rows, memberships) = await World.WithDbAsync(async d => (
            await d.Doctors.CountAsync(x => x.UserId == userId && x.ClinicId == Clinic.Id),
            await d.Memberships.CountAsync(m => m.UserId == userId && m.ClinicId == Clinic.Id)));
        Assert.Equal(1, rows);
        Assert.Equal(1, memberships);
    }

    [Fact]
    public async Task The_same_number_in_any_shape_is_the_same_account()
    {
        var phone = NewMobile();
        var local = "0" + phone[3..];
        var bare = phone[1..];

        var created = await ClinicAdmin.PostAsync(Route, Body(phone));
        Assert.Equal(201, created.StatusCode);

        // The app, the site and a receptionist type the same number three ways: they are one account, not three.
        foreach (var shape in new[] { local, bare, "+20" + bare[2..] })
        {
            var again = await ClinicAdmin.PostAsync(Route, Body(shape));
            Assert.Equal(409, again.StatusCode);
            Assert.Equal("MEMBERSHIP_EXISTS", again.Code);
        }

        Assert.Equal(1, await World.WithDbAsync(d => d.Users.CountAsync(u => u.Phone == phone)));
        Assert.Equal(1, await World.WithDbAsync(d => d.Doctors.CountAsync(x => x.ClinicId == Clinic.Id && x.Id == created.Id)));
    }

}

// The test environment hands the login code back to a test phone only when the number is listed in
// Auth:ShowOtpStaffPhones: a code for a staff number opens a clinic, not one patient's own bookings. A doctor the
// dashboard just added is a staff number like any other, which is the note the PR carries.
public sealed class DashboardAddedDoctorOtpTests(PostgresFixture db) : Phase2TestBase(db, new Dictionary<string, string?>
{
    ["Auth:ShowOtpInResponse"] = "true",
    ["Auth:ShowOtpStaffPhones:0"] = "+201099998888",
})
{
    private const string Route = "/api/v1/dashboard/doctors";

    [Fact]
    public async Task A_doctor_added_from_the_dashboard_signs_in_on_the_test_environment_only_when_his_number_is_listed()
    {
        var listed = await ClinicAdmin.PostAsync(Route, new { phone = "+201099998888", nameAr = "دكتور مدرج", specialtyId = ReferenceData.InternalMedicineId });
        Assert.Equal(201, listed.StatusCode);

        var listedCode = await World.Anonymous().PostAsync("/api/v1/auth/otp/request", new { phone = "+201099998888" });
        Assert.Equal(200, listedCode.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(listedCode["devOtp"].GetString()));

        var unlisted = await ClinicAdmin.PostAsync(Route, new { phone = "+201099997777", nameAr = "دكتور مش مدرج", specialtyId = ReferenceData.InternalMedicineId });
        Assert.Equal(201, unlisted.StatusCode);

        var unlistedCode = await World.Anonymous().PostAsync("/api/v1/auth/otp/request", new { phone = "+201099997777" });
        Assert.Equal(204, unlistedCode.StatusCode);
    }
}
