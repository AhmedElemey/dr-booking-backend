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

    // What the clinic admin would have set on the doctor's row.
    private Task SetClinicTermsAsync(decimal fee, int years) =>
        World.WithDbAsync(async d =>
        {
            var row = await d.Doctors.FirstAsync(x => x.Id == Doctor.Id);
            row.ConsultationFeeEgp = fee;
            row.YearsExperience = years;
            await d.SaveChangesAsync();
            return 0;
        });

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
    public async Task A_doctor_edits_his_bio_and_specialty_but_not_his_fee()
    {
        await SetClinicTermsAsync(250, 8);
        var bio = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            nameAr = Doctor.NameAr,
            nameEn = Doctor.NameEn,
            bioEn = "Fifteen years of endodontics",
            specialtyId = Moonlight.Api.Infrastructure.ReferenceData.GeneralDentistryId,
            consultationFeeEgp = 250,
            yearsExperience = 8,
        });
        Assert.Equal(200, bio.StatusCode);
        Assert.Equal("Fifteen years of endodontics",
            await World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == Doctor.Id).Select(x => x.BioEn).FirstAsync()));

        // His fee is the clinic's: raising it himself is refused, and the row keeps the old fee.
        var raised = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            nameAr = Doctor.NameAr,
            nameEn = Doctor.NameEn,
            specialtyId = Moonlight.Api.Infrastructure.ReferenceData.GeneralDentistryId,
            consultationFeeEgp = 900,
            yearsExperience = 8,
        });
        Assert.Equal(403, raised.StatusCode);
        Assert.NotEqual(900m, await World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == Doctor.Id).Select(x => x.ConsultationFeeEgp).FirstAsync()));

        // Another doctor of the same clinic is outside his scope: not found, not a 403 that would confirm it exists.
        var other = await World.NewDoctorAsync(Clinic, "Other Doctor");
        var foreign = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{other.Id}", Body("Renamed by a colleague"));
        Assert.Equal(404, foreign.StatusCode);
    }

    [Fact]
    public async Task A_doctor_who_leaves_his_fee_out_is_refused_and_the_fee_stays()
    {
        // The seeded doctor has no fee and no years, so leaving them out would not be a change. The clinic sets both
        // first, the way a real clinic admin would, and then the doctor's omission is a change attempt.
        await SetClinicTermsAsync(250, 8);
        var before = await World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == Doctor.Id).Select(x => x.ConsultationFeeEgp).FirstAsync());

        // No fee in the body: that would clear it, so it is a change attempt like any other.
        var omitted = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            nameAr = Doctor.NameAr,
            nameEn = Doctor.NameEn,
            bioEn = "Trying to slip past",
            specialtyId = Moonlight.Api.Infrastructure.ReferenceData.GeneralDentistryId,
        });
        Assert.Equal(403, omitted.StatusCode);

        // The same with the fee sent as null.
        var nulled = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            nameAr = Doctor.NameAr,
            nameEn = Doctor.NameEn,
            specialtyId = Moonlight.Api.Infrastructure.ReferenceData.GeneralDentistryId,
            consultationFeeEgp = (decimal?)null,
            yearsExperience = 8,
        });
        Assert.Equal(403, nulled.StatusCode);

        var after = await World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == Doctor.Id).Select(x => x.ConsultationFeeEgp).FirstAsync());
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Reception_can_read_a_doctor_but_not_edit_him()
    {
        Assert.Equal(200, (await Staff.GetAsync($"/api/v1/dashboard/doctors/{Doctor.Id}")).StatusCode);
        Assert.Equal(403, (await Staff.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", Body("Renamed by reception"))).StatusCode);
    }
}
