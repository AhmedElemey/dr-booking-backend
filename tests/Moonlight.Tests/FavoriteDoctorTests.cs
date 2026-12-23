using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A patient's own list of doctors (F9). The favourite belongs to the account, not to a clinic, because a doctor is a
// platform-wide person; the row survives the doctor being unpublished, and the list is the only thing that hides him.
public class FavoriteDoctorTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Url = "/api/v1/me/favorites";

    private Task<int> CountAsync(Guid patientUserId, Guid doctorId) =>
        World.WithDbAsync(db => db.FavoriteDoctors.CountAsync(f => f.PatientUserId == patientUserId && f.DoctorId == doctorId));

    // The switch is per clinic, so a test of it needs two clinics: with one clinic the deployment default and the clinic's
    // own answer are the same value, and the bug that shipped (a clinic refused while its doctors showed the heart) hides.
    private void SetClinicSwitch(Guid clinicId, bool on) =>
        Factory.Services.GetRequiredService<ClinicFeatureOverrides>()
            .SetLocal(clinicId, new Dictionary<string, bool> { [FeatureKeys.FavoriteDoctors] = on });

    [Fact]
    public async Task Saving_the_same_doctor_twice_is_one_row()
    {
        Enable(FeatureKeys.FavoriteDoctors);
        var patient = await World.NewPatientAsync();

        var first = await patient.PostAsync($"{Url}/{Doctor.Id}");
        var second = await patient.PostAsync($"{Url}/{Doctor.Id}");

        Assert.Equal(200, first.StatusCode);
        Assert.Equal(200, second.StatusCode);
        Assert.Equal(Doctor.Id, second.Body.GetProperty("doctorId").GetGuid());
        Assert.Equal(1, await CountAsync(patient.User!.Id, Doctor.Id));
        Assert.Equal(1, (await patient.GetAsync(Url)).Body.GetArrayLength());
    }

    [Fact]
    public async Task Deleting_removes_the_doctor_and_deleting_again_is_not_found()
    {
        Enable(FeatureKeys.FavoriteDoctors);
        var patient = await World.NewPatientAsync();
        await patient.PostAsync($"{Url}/{Doctor.Id}");

        var removed = await patient.DeleteAsync($"{Url}/{Doctor.Id}");
        var again = await patient.DeleteAsync($"{Url}/{Doctor.Id}");

        Assert.Equal(204, removed.StatusCode);
        Assert.Equal(404, again.StatusCode);
        Assert.Equal(0, await CountAsync(patient.User!.Id, Doctor.Id));
        Assert.Equal(0, (await patient.GetAsync(Url)).Body.GetArrayLength());
    }

    [Fact]
    public async Task The_list_is_the_callers_own()
    {
        Enable(FeatureKeys.FavoriteDoctors);
        var mine = await World.NewPatientAsync();
        var someoneElse = await World.NewPatientAsync();
        await mine.PostAsync($"{Url}/{Doctor.Id}");

        var theirs = await someoneElse.GetAsync(Url);

        Assert.Equal(200, theirs.StatusCode);
        Assert.Equal(0, theirs.Body.GetArrayLength());
        Assert.Equal(1, (await mine.GetAsync(Url)).Body.GetArrayLength());
    }

    // A doctor is platform-wide: saving one who works at another clinic is not a cross-clinic read, and it works.
    [Fact]
    public async Task A_doctor_from_another_clinic_can_be_saved()
    {
        Enable(FeatureKeys.FavoriteDoctors);
        var otherClinic = await World.NewClinicAsync("Other Clinic");
        var otherDoctor = await World.NewDoctorAsync(otherClinic, "Dr Other");
        var patient = await World.NewPatientAsync();

        var response = await patient.PostAsync($"{Url}/{otherDoctor.Id}");

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(1, await CountAsync(patient.User!.Id, otherDoctor.Id));
    }

    [Fact]
    public async Task An_unpublished_doctor_is_hidden_but_kept()
    {
        Enable(FeatureKeys.FavoriteDoctors);
        var patient = await World.NewPatientAsync();
        await patient.PostAsync($"{Url}/{Doctor.Id}");

        await World.WithDbAsync(async db =>
        {
            var doctor = await db.Doctors.FirstAsync(d => d.Id == Doctor.Id);
            doctor.IsPublished = false;
            await db.SaveChangesAsync();
            return 0;
        });

        var list = await patient.GetAsync(Url);

        Assert.Equal(0, list.Body.GetArrayLength());
        Assert.Equal(1, await CountAsync(patient.User!.Id, Doctor.Id));
    }

    // A doctor nobody can book is not something to save: the add answers 404 rather than writing a row the list will hide.
    [Fact]
    public async Task An_unpublished_doctor_cannot_be_saved()
    {
        Enable(FeatureKeys.FavoriteDoctors);
        var unpublished = await World.NewDoctorAsync(Clinic, "Dr Hidden", published: false);
        var patient = await World.NewPatientAsync();

        var response = await patient.PostAsync($"{Url}/{unpublished.Id}");

        Assert.Equal(404, response.StatusCode);
        Assert.Equal(0, await CountAsync(patient.User!.Id, unpublished.Id));
    }

    [Fact]
    public async Task The_switch_off_refuses_the_save_and_answers_the_list_empty()
    {
        Disable(FeatureKeys.FavoriteDoctors);
        var patient = await World.NewPatientAsync();

        var list = await patient.GetAsync(Url);
        var save = await patient.PostAsync($"{Url}/{Doctor.Id}");

        // The list answers rather than refusing (B17): it is the patient's own record, empty here because he saved
        // nothing, and a patient has to be able to see and clear what he saved whatever a clinic does later.
        Assert.Equal(200, list.StatusCode);
        Assert.Equal(0, list.Body.GetArrayLength());
        // The save is refused: no clinic on this deployment has the switch on, so no doctor may be saved.
        Assert.Equal(403, save.StatusCode);
        Assert.Equal("FEATURE_DISABLED", save.Code);
    }

    [Fact]
    public async Task A_clinic_user_cannot_use_the_patients_list()
    {
        Enable(FeatureKeys.FavoriteDoctors);

        var list = await Staff.GetAsync(Url);
        var save = await Staff.PostAsync($"{Url}/{Doctor.Id}");

        Assert.Equal(403, list.StatusCode);
        Assert.Equal(403, save.StatusCode);
    }

    // The cap from the plan: 100 doctors per patient, and the 101st is refused rather than dropped silently. Rows are
    // written straight to the database because the point is the count, not a hundred round trips.
    [Fact]
    public async Task The_101st_favourite_is_refused()
    {
        Enable(FeatureKeys.FavoriteDoctors);
        var patient = await World.NewPatientAsync();
        var patientUserId = patient.User!.Id;
        var oneHundredth = await World.WithDbAsync(async db =>
        {
            for (var i = 0; i < 100; i++)
            {
                var user = new User { Phone = TestWorld.NewPhone(), FullName = $"Dr {i}", Role = UserRole.Doctor, CreatedAt = Now };
                var doctor = new Doctor
                {
                    UserId = user.Id,
                    ClinicId = Clinic.Id,
                    SpecialtyId = Moonlight.Api.Infrastructure.ReferenceData.GeneralDentistryId,
                    Slug = $"dr-{i}-{Guid.NewGuid():N}"[..24],
                    NameAr = $"طبيب {i}",
                    NameEn = $"Dr {i}",
                    IsPublished = true,
                    CreatedAt = Now,
                };
                db.Users.Add(user);
                db.Doctors.Add(doctor);
                db.FavoriteDoctors.Add(new FavoriteDoctor { PatientUserId = patientUserId, DoctorId = doctor.Id, CreatedAt = Now });
            }

            await db.SaveChangesAsync();
            return await db.Doctors.Where(d => d.ClinicId == Clinic.Id).OrderByDescending(d => d.CreatedAt).Select(d => d.Id).FirstAsync();
        });

        var response = await patient.PostAsync($"{Url}/{Doctor.Id}");

        Assert.Equal(409, response.StatusCode);
        Assert.Equal("FAVORITES_FULL", response.Code);
        Assert.Equal(100, await World.WithDbAsync(db => db.FavoriteDoctors.CountAsync(f => f.PatientUserId == patientUserId)));
        Assert.True(oneHundredth != Guid.Empty);
    }

    // Patients are deleted by removing the users row, and the favourites are the patient's own: they must not outlive
    // the account.
    [Fact]
    public async Task Deleting_the_account_takes_the_favourites_with_it()
    {
        Enable(FeatureKeys.FavoriteDoctors);
        var patient = await World.NewPatientAsync();
        var patientUserId = patient.User!.Id;
        await patient.PostAsync($"{Url}/{Doctor.Id}");

        var deleted = await patient.DeleteAsync("/api/v1/me");

        Assert.Equal(204, deleted.StatusCode);
        Assert.Equal(0, await World.WithDbAsync(db => db.FavoriteDoctors.CountAsync(f => f.PatientUserId == patientUserId)));
    }

    // The defect: the switch answered for the deployment, not for the doctor's clinic. A clinic with favourites on was
    // refused while its own doctors showed the heart on the live site.
    [Fact]
    public async Task A_clinic_with_the_switch_on_can_save_its_doctors_while_the_default_is_off()
    {
        Disable(FeatureKeys.FavoriteDoctors);
        var clinic = await World.NewClinicAsync("Sara Clinic");
        var doctor = await World.NewDoctorAsync(clinic, "Dr Sara");
        SetClinicSwitch(clinic.Id, true);
        var patient = await World.NewPatientAsync();

        var response = await patient.PostAsync($"{Url}/{doctor.Id}");

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(1, await CountAsync(patient.User!.Id, doctor.Id));
    }

    // And the other side of it: a clinic that never turned it on is refused, whatever another clinic in the platform does.
    [Fact]
    public async Task A_clinic_without_the_switch_is_refused_while_another_clinic_has_it()
    {
        Disable(FeatureKeys.FavoriteDoctors);
        var on = await World.NewClinicAsync("Sara Clinic");
        var off = await World.NewClinicAsync("Bakly Clinic");
        var offDoctor = await World.NewDoctorAsync(off, "Dr Bakly");
        SetClinicSwitch(on.Id, true);
        SetClinicSwitch(off.Id, false);
        var patient = await World.NewPatientAsync();

        var response = await patient.PostAsync($"{Url}/{offDoctor.Id}");

        Assert.Equal(403, response.StatusCode);
        Assert.Equal("FEATURE_DISABLED", response.Code);
        Assert.Equal(0, await CountAsync(patient.User!.Id, offDoctor.Id));
    }

    // Turning the switch off must not trap a patient with a list he cannot clear.
    [Fact]
    public async Task A_saved_doctor_can_be_removed_while_the_switch_is_off()
    {
        Enable(FeatureKeys.FavoriteDoctors);
        var patient = await World.NewPatientAsync();
        await patient.PostAsync($"{Url}/{Doctor.Id}");
        Disable(FeatureKeys.FavoriteDoctors);

        var removed = await patient.DeleteAsync($"{Url}/{Doctor.Id}");

        Assert.Equal(204, removed.StatusCode);
        Assert.Equal(0, await CountAsync(patient.User!.Id, Doctor.Id));
    }

    // No Enable here on purpose: the shipped clinic.config.json is what turns favourites on for every patient.
    [Fact]
    public async Task Favourites_are_on_for_every_clinic_by_default()
    {
        var otherClinic = await World.NewClinicAsync("Sara Clinic");
        var otherDoctor = await World.NewDoctorAsync(otherClinic, "Dr Sara");
        var patient = await World.NewPatientAsync();

        Assert.Equal(200, (await patient.PostAsync($"{Url}/{Doctor.Id}")).StatusCode);
        Assert.Equal(200, (await patient.PostAsync($"{Url}/{otherDoctor.Id}")).StatusCode);
        Assert.Equal(2, (await patient.GetAsync(Url)).Body.GetArrayLength());
    }

    // With the platform default on, a clinic that turned it off still refuses new saves of its own doctors only.
    [Fact]
    public async Task A_clinic_that_turned_it_off_is_refused_while_the_default_is_on()
    {
        var off = await World.NewClinicAsync("Bakly Clinic");
        var offDoctor = await World.NewDoctorAsync(off, "Dr Bakly");
        SetClinicSwitch(off.Id, false);
        var patient = await World.NewPatientAsync();

        var refused = await patient.PostAsync($"{Url}/{offDoctor.Id}");

        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
        Assert.Equal(200, (await patient.PostAsync($"{Url}/{Doctor.Id}")).StatusCode);
    }

    // The list is the patient's: a clinic that turns favourites off stops new saves, and what he saved before stays on his
    // list, where he can still remove it. A hidden row would hold one of his 100 places with no way to free it.
    [Fact]
    public async Task The_list_keeps_a_doctor_whose_clinic_switched_favourites_off_and_he_can_be_removed()
    {
        var on = await World.NewClinicAsync("Sara Clinic");
        var off = await World.NewClinicAsync("Bakly Clinic");
        var onDoctor = await World.NewDoctorAsync(on, "Dr Sara");
        var offDoctor = await World.NewDoctorAsync(off, "Dr Bakly");
        var patient = await World.NewPatientAsync();
        await patient.PostAsync($"{Url}/{onDoctor.Id}");
        await patient.PostAsync($"{Url}/{offDoctor.Id}");
        SetClinicSwitch(off.Id, false);

        var list = await patient.GetAsync(Url);
        var removed = await patient.DeleteAsync($"{Url}/{offDoctor.Id}");

        Assert.Equal(200, list.StatusCode);
        Assert.Equal(
            new[] { onDoctor.Id, offDoctor.Id }.Order(),
            list.Body.EnumerateArray().Select(d => d.GetProperty("doctorId").GetGuid()).Order());
        Assert.Equal(204, removed.StatusCode);
        Assert.Equal(onDoctor.Id, Assert.Single((await patient.GetAsync(Url)).Body.EnumerateArray()).GetProperty("doctorId").GetGuid());
    }

    // The clients gate the heart on the doctor payload, so the payload must answer with the doctor's own clinic, not the
    // deployment default. This is the read that was wrong on the live site.
    [Fact]
    public async Task The_doctor_payload_carries_his_own_clinics_switch()
    {
        Disable(FeatureKeys.FavoriteDoctors);
        var on = await World.NewClinicAsync("Sara Clinic");
        var off = await World.NewClinicAsync("Bakly Clinic");
        var onDoctor = await World.NewDoctorAsync(on, "Dr Sara");
        var offDoctor = await World.NewDoctorAsync(off, "Dr Bakly");
        SetClinicSwitch(on.Id, true);
        SetClinicSwitch(off.Id, false);
        var patient = await World.NewPatientAsync();

        var onProfile = await patient.GetAsync($"/api/v1/doctors/{onDoctor.Slug}");
        var offProfile = await patient.GetAsync($"/api/v1/doctors/{offDoctor.Slug}");

        Assert.Equal(200, onProfile.StatusCode);
        Assert.True(onProfile.Body.GetProperty("favoritesEnabled").GetBoolean());
        Assert.Equal(200, offProfile.StatusCode);
        Assert.False(offProfile.Body.GetProperty("favoritesEnabled").GetBoolean());
    }
}
