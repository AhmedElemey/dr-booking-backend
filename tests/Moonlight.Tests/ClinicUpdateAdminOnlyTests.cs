using Microsoft.EntityFrameworkCore;

namespace Moonlight.Tests;

// The clinic page is the clinic's own identity: its name, address, phone and what it shows the public. Only the clinic
// admin changes it. Reception works the diary and the front desk, not the clinic's page, so the update is refused for it
// and nothing is written.
public class ClinicUpdateAdminOnlyTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static object Body(string nameEn) => new
    {
        nameAr = "عيادة الاختبار",
        nameEn,
        addressAr = "عنوان",
        addressEn = "Address",
        city = "Cairo",
        phone = "+20221234567",
    };

    [Fact]
    public async Task Reception_cannot_change_the_clinic()
    {
        var before = await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == Clinic.Id));

        var refused = await Staff.PutAsync("/api/v1/dashboard/clinic", Body("Renamed by reception"));

        Assert.Equal(403, refused.StatusCode);
        var after = await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == Clinic.Id));
        Assert.Equal(before.NameEn, after.NameEn);
        Assert.Equal(before.Phone, after.Phone);
    }

    [Fact]
    public async Task A_doctor_cannot_change_the_clinic()
    {
        var refused = await DoctorSession.PutAsync("/api/v1/dashboard/clinic", Body("Renamed by a doctor"));

        Assert.Equal(403, refused.StatusCode);
    }

    [Fact]
    public async Task The_clinic_admin_can()
    {
        var updated = await ClinicAdmin.PutAsync("/api/v1/dashboard/clinic", Body("Renamed by the admin"));

        Assert.Equal(200, updated.StatusCode);
        Assert.Equal("Renamed by the admin", updated["nameEn"].GetString());
        var stored = await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == Clinic.Id));
        Assert.Equal("Renamed by the admin", stored.NameEn);
    }
}
