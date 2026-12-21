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

    // A body that leaves the fee and the years out keeps them: only a field the body carries can be a change, so a
    // doctor editing his bio sends his bio alone (Ahmed, Dec 21, 2026). Sending the fee as null is a change, because it
    // would clear what the clinic set.
    [Fact]
    public async Task A_doctor_who_leaves_his_fee_out_keeps_it_and_may_not_clear_it()
    {
        await SetClinicTermsAsync(250, 8);

        var bio = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            bioEn = "Fifteen years of endodontics",
            specialtyId = Moonlight.Api.Infrastructure.ReferenceData.GeneralDentistryId,
        });
        Assert.Equal(200, bio.StatusCode);
        var row = await RowAsync();
        Assert.Equal("Fifteen years of endodontics", row.BioEn);
        Assert.Equal(250m, row.ConsultationFeeEgp);
        Assert.Equal(8, row.YearsExperience);

        var nulled = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            consultationFeeEgp = (decimal?)null,
        });
        Assert.Equal(403, nulled.StatusCode);
        Assert.Equal(250m, (await RowAsync()).ConsultationFeeEgp);
    }

    [Fact]
    public async Task The_admin_sends_one_field_and_the_rest_of_the_row_keeps_its_value()
    {
        await SetClinicTermsAsync(250, 8);
        var before = await RowAsync();

        var updated = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new { consultationFeeEgp = 275 });

        Assert.Equal(200, updated.StatusCode);
        var after = await RowAsync();
        Assert.Equal(275m, after.ConsultationFeeEgp);
        Assert.Equal(before.NameAr, after.NameAr);
        Assert.Equal(before.NameEn, after.NameEn);
        Assert.Equal(before.BioEn, after.BioEn);
        Assert.Equal(before.SpecialtyId, after.SpecialtyId);
        Assert.Equal(before.YearsExperience, after.YearsExperience);
        Assert.Equal(before.IsPublished, after.IsPublished);
    }

    [Fact]
    public async Task A_full_row_that_leaves_a_field_out_does_not_clear_it()
    {
        await SetClinicTermsAsync(250, 8);

        var updated = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            nameAr = Doctor.NameAr,
            nameEn = "Renamed without the years",
            specialtyId = ReferenceData.GeneralDentistryId,
            consultationFeeEgp = 250,
        });

        Assert.Equal(200, updated.StatusCode);
        var row = await RowAsync();
        Assert.Equal("Renamed without the years", row.NameEn);
        Assert.Equal(8, row.YearsExperience);
        Assert.Equal(250m, row.ConsultationFeeEgp);
    }

    [Fact]
    public async Task A_wrong_value_is_refused_and_nothing_is_written()
    {
        await SetClinicTermsAsync(250, 8);
        var before = await RowAsync();

        var negativeFee = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new { consultationFeeEgp = -1 });
        Assert.Equal(400, negativeFee.StatusCode);
        Assert.Equal("VALIDATION_FAILED", negativeFee.Code);
        Assert.True(negativeFee.Body.GetProperty("errors").TryGetProperty("consultationFeeEgp", out _), "the fee field carries the reason");

        var blankName = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new { nameAr = " " });
        Assert.Equal(400, blankName.StatusCode);

        var tooManyYears = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new { yearsExperience = 120 });
        Assert.Equal(400, tooManyYears.StatusCode);

        var unknownSpecialty = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new { specialtyId = Guid.NewGuid() });
        Assert.Equal(400, unknownSpecialty.StatusCode);
        Assert.Equal("VALIDATION_FAILED", unknownSpecialty.Code);

        Assert.Equal(before, await RowAsync());
    }

    [Fact]
    public async Task A_body_that_carries_no_field_changes_nothing()
    {
        await SetClinicTermsAsync(250, 8);
        var before = await RowAsync();

        var empty = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new { });

        Assert.Equal(200, empty.StatusCode);
        Assert.Equal(before, await RowAsync());
    }

    // The doctor's row as the database holds it, for a test that has to show what an edit did and did not touch.
    private Task<DoctorRow> RowAsync() => World.WithDbAsync(d => d.Doctors.AsNoTracking()
        .Where(x => x.Id == Doctor.Id)
        .Select(x => new DoctorRow(x.NameAr, x.NameEn, x.BioEn, x.SpecialtyId, x.YearsExperience, x.ConsultationFeeEgp, x.IsPublished))
        .FirstAsync());

    private sealed record DoctorRow(string NameAr, string NameEn, string? BioEn, Guid SpecialtyId, int? YearsExperience, decimal? ConsultationFeeEgp, bool IsPublished);

    [Fact]
    public async Task Reception_can_read_a_doctor_but_not_edit_him()
    {
        Assert.Equal(200, (await Staff.GetAsync($"/api/v1/dashboard/doctors/{Doctor.Id}")).StatusCode);
        Assert.Equal(403, (await Staff.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", Body("Renamed by reception"))).StatusCode);
    }
}
