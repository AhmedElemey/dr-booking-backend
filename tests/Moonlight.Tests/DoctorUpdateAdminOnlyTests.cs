using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// A doctor's page carries his name, bio, specialty, fee and whether he is published. The clinic admin runs it, and a
// doctor keeps his own. Reception does not: it works the diary, so the update is refused and nothing is written.
public class DoctorUpdateAdminOnlyTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static object Body(string nameEn) => new
    {
        nameAr = "د. اختبار",
        nameEn,
        specialtyId = ReferenceData.GeneralDentistryId,
        consultationFeeEgp = 250,
    };

    private Task<string> NameEnAsync() => World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == Doctor.Id).Select(x => x.NameEn).FirstAsync());

    [Fact]
    public async Task Reception_cannot_change_a_doctor()
    {
        var before = await NameEnAsync();

        var refused = await Staff.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", Body("Renamed by reception"));

        Assert.Equal(403, refused.StatusCode);
        Assert.Equal(before, await NameEnAsync());
    }

    [Fact]
    public async Task The_clinic_admin_can()
    {
        var updated = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", Body("Renamed by the admin"));

        Assert.Equal(200, updated.StatusCode);
        Assert.Equal("Renamed by the admin", await NameEnAsync());
    }

    [Fact]
    public async Task A_doctor_can_still_edit_himself_but_not_another_doctor()
    {
        var other = await World.NewDoctorAsync(Clinic, "Other Doctor");

        var own = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", Body("Renamed by himself"));
        Assert.Equal(200, own.StatusCode);
        Assert.Equal("Renamed by himself", await NameEnAsync());

        // Another doctor of the same clinic is outside his scope: not found, not a 403 that would confirm it exists.
        var foreign = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{other.Id}", Body("Renamed by a colleague"));
        Assert.Equal(404, foreign.StatusCode);
        var otherName = await World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == other.Id).Select(x => x.NameEn).FirstAsync());
        Assert.Equal("Other Doctor", otherName);
    }
}
