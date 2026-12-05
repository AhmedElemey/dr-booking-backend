using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// A phone that already has an account is a person the clinic is adding, not a duplicate account.
public sealed class TeamMembershipFixture : IAsyncLifetime
{
    private readonly PostgresFixture _db = new();

    public MoonlightApiFactory Factory { get; private set; } = null!;

    public TestWorld World { get; private set; } = null!;

    public Clinic Cairo { get; private set; } = null!;

    public Clinic Alexandria { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        Factory = new MoonlightApiFactory(_db.ConnectionString);
        World = new TestWorld(Factory);
        Cairo = await World.NewClinicAsync("Cairo Clinic");
        Alexandria = await World.NewClinicAsync("Alex Clinic", city: "Alexandria");
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _db.DisposeAsync();
    }
}

public class TeamMembershipTests(TeamMembershipFixture fixture) : IClassFixture<TeamMembershipFixture>
{
    [Fact]
    public async Task A_staff_member_of_one_clinic_joins_another_without_a_second_account()
    {
        var admin = await fixture.World.LoginAsync(await fixture.World.NewAdminAsync());
        var staff = await fixture.World.NewStaffAsync(fixture.Cairo);

        var response = await admin.PostAsync($"/api/v1/admin/clinics/{fixture.Alexandria.Id}/users",
            new { phone = staff.Phone, fullName = staff.FullName, role = "ClinicStaff" });

        Assert.Equal(201, response.StatusCode);
        Assert.Equal(staff.Id, response["id"].GetGuid());
        Assert.Equal(fixture.Alexandria.Id, response["clinicId"].GetGuid());
        Assert.Equal(2, await fixture.World.WithDbAsync(db => Task.FromResult(db.Memberships.Count(m => m.UserId == staff.Id))));
    }

    [Fact]
    public async Task A_doctor_of_one_clinic_gets_a_profile_in_the_clinic_that_adds_them()
    {
        var admin = await fixture.World.LoginAsync(await fixture.World.NewAdminAsync());
        var doctor = await fixture.World.NewDoctorAsync(fixture.Cairo, "Amr Hassan");
        var user = await fixture.World.WithDbAsync(db => Task.FromResult(db.Users.Single(u => u.Id == doctor.UserId)));

        var response = await admin.PostAsync($"/api/v1/admin/clinics/{fixture.Alexandria.Id}/users", new
        {
            phone = user.Phone,
            fullName = user.FullName,
            role = "Doctor",
            nameAr = "عمرو حسن",
            nameEn = "Amr Hassan",
            specialtyId = ReferenceData.GeneralDentistryId,
        });

        Assert.Equal(201, response.StatusCode);
        Assert.Equal(user.Id, response["id"].GetGuid());
        Assert.NotEqual(doctor.Id, response["doctorId"].GetGuid());
        var profiles = await fixture.World.WithDbAsync(db => Task.FromResult(db.Doctors.IgnoreQueryFilters().Count(d => d.UserId == user.Id)));
        Assert.Equal(2, profiles);
    }

    [Fact]
    public async Task Adding_the_same_person_to_the_same_clinic_twice_says_so()
    {
        var admin = await fixture.World.LoginAsync(await fixture.World.NewAdminAsync());
        var staff = await fixture.World.NewStaffAsync(fixture.Cairo);

        var response = await admin.PostAsync($"/api/v1/admin/clinics/{fixture.Cairo.Id}/users",
            new { phone = staff.Phone, fullName = staff.FullName, role = "ClinicStaff" });

        Assert.Equal(409, response.StatusCode);
        Assert.Equal("MEMBERSHIP_EXISTS", response.Code);
    }

    [Fact]
    public async Task A_patient_phone_is_still_refused()
    {
        var admin = await fixture.World.LoginAsync(await fixture.World.NewAdminAsync());
        var patient = await fixture.World.NewPatientAsync();

        var response = await admin.PostAsync($"/api/v1/admin/clinics/{fixture.Cairo.Id}/users",
            new { phone = patient.User!.Phone, fullName = "X", role = "ClinicStaff" });

        Assert.Equal(409, response.StatusCode);
        Assert.Equal("PHONE_IN_USE", response.Code);
    }
}
