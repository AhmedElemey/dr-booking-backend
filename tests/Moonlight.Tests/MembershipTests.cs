using System.Net.Http.Headers;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// A person's clinics are rows: one doctor can hold a membership in two clinics, and the token answers for one of them.
public class MembershipTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Session AsNewClient(Session source, Resp response)
    {
        var client = Factory.CreateClient();
        var token = response["accessToken"].GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Session(client, source.User, token, response["refreshToken"].GetString());
    }

    // A second doctor row for the same user, in another clinic, with its own membership.
    private async Task<Doctor> SecondClinicDoctorAsync(Clinic clinic)
    {
        return await World.WithDbAsync(async db =>
        {
            var doctor = new Doctor
            {
                UserId = Doctor.UserId,
                ClinicId = clinic.Id,
                SpecialtyId = ReferenceData.GeneralDentistryId,
                Slug = Moonlight.Api.Common.Slug.From("dr-second-" + Guid.NewGuid().ToString("N")[..6], "doctor"),
                NameEn = "Dr Second",
                NameAr = "د. الثاني",
                IsPublished = true,
                CreatedAt = Factory.Clock.UtcNow,
            };
            db.Doctors.Add(doctor);
            db.Memberships.Add(new Membership
            {
                UserId = Doctor.UserId,
                ClinicId = clinic.Id,
                Role = UserRole.Doctor,
                CreatedAt = Factory.Clock.UtcNow.AddMinutes(1),
            });
            await db.SaveChangesAsync();
            return doctor;
        });
    }

    [Fact]
    public async Task A_single_clinic_sign_in_answers_the_clinic_it_always_did()
    {
        var session = await World.LoginAsync(Staff.User!);
        var refreshed = await session.PostAsync("/api/v1/auth/refresh", new { refreshToken = session.RefreshToken });

        Assert.Equal(200, refreshed.StatusCode);
        Assert.Equal(Clinic.Id, refreshed["user"].GetProperty("clinicId").GetGuid());
        var memberships = refreshed["memberships"];
        Assert.Equal(1, memberships.GetArrayLength());
        Assert.Equal(Clinic.Id, memberships[0].GetProperty("clinicId").GetGuid());
        Assert.Equal("ClinicStaff", memberships[0].GetProperty("role").GetString());
        Assert.False(memberships[0].GetProperty("isClinicAdmin").GetBoolean());
        // Reception has no doctor profile, so the membership answers no doctor id: not a zero GUID.
        Assert.Equal(System.Text.Json.JsonValueKind.Null, memberships[0].GetProperty("doctorId").ValueKind);

        var clinic = await AsNewClient(session, refreshed).GetAsync("/api/v1/dashboard/clinic");
        Assert.Equal(200, clinic.StatusCode);
        Assert.Equal(Clinic.Id, clinic["id"].GetGuid());
    }

    [Fact]
    public async Task A_doctor_in_two_clinics_signs_in_to_the_first_and_can_switch()
    {
        var second = await World.NewClinicAsync("Second Clinic");
        var secondDoctor = await SecondClinicDoctorAsync(second);

        var doctorUser = await World.WithDbAsync(db => db.Users.FirstAsync(u => u.Id == Doctor.UserId));
        var session = await World.LoginAsync(doctorUser);
        var chosen = await session.PostAsync("/api/v1/auth/clinic", new { clinicId = second.Id });

        Assert.Equal(200, chosen.StatusCode);
        Assert.Equal(second.Id, chosen["user"].GetProperty("clinicId").GetGuid());
        Assert.Equal(secondDoctor.Id, chosen["user"].GetProperty("doctorId").GetGuid());
        var memberships = chosen["memberships"];
        Assert.Equal(2, memberships.GetArrayLength());
        Assert.Contains(memberships.EnumerateArray(), m => m.GetProperty("clinicId").GetGuid() == Clinic.Id);
        Assert.Contains(memberships.EnumerateArray(), m => m.GetProperty("clinicId").GetGuid() == second.Id);

        // The new token answers for the clinic that was chosen, not the one the first token held.
        var clinic = await AsNewClient(session, chosen).GetAsync("/api/v1/dashboard/clinic");
        Assert.Equal(200, clinic.StatusCode);
        Assert.Equal(second.Id, clinic["id"].GetGuid());

        var firstClinic = await session.GetAsync("/api/v1/dashboard/clinic");
        Assert.Equal(Clinic.Id, firstClinic["id"].GetGuid());

        // A refresh keeps the chosen clinic instead of falling back to the first membership.
        var switched = AsNewClient(session, chosen);
        var refreshed = await switched.PostAsync("/api/v1/auth/refresh", new { refreshToken = chosen["refreshToken"].GetString() });
        Assert.Equal(200, refreshed.StatusCode);
        var afterRefresh = await AsNewClient(session, refreshed).GetAsync("/api/v1/dashboard/clinic");
        Assert.Equal(second.Id, afterRefresh["id"].GetGuid());
    }

    [Fact]
    public async Task A_doctor_with_two_memberships_signs_in_to_the_earliest_one()
    {
        var second = await World.NewClinicAsync("Second Clinic");
        await SecondClinicDoctorAsync(second);

        var doctorUser = await World.WithDbAsync(db => db.Users.FirstAsync(u => u.Id == Doctor.UserId));
        var session = await World.LoginAsync(doctorUser);
        var clinic = await session.GetAsync("/api/v1/dashboard/clinic");

        Assert.Equal(200, clinic.StatusCode);
        Assert.Equal(Clinic.Id, clinic["id"].GetGuid());
    }

    [Fact]
    public async Task Choosing_a_clinic_the_person_has_no_membership_in_is_not_found()
    {
        var other = await World.NewClinicAsync("Other Clinic");
        var session = await World.LoginAsync(Staff.User!);

        var guessed = await session.PostAsync("/api/v1/auth/clinic", new { clinicId = other.Id });
        var unknown = await session.PostAsync("/api/v1/auth/clinic", new { clinicId = Guid.NewGuid() });
        var missing = await session.PostAsync("/api/v1/auth/clinic", new { });

        Assert.Equal(404, guessed.StatusCode);
        Assert.Equal(404, unknown.StatusCode);
        Assert.Equal(400, missing.StatusCode);
    }

    [Fact]
    public async Task A_patient_signs_in_with_no_memberships()
    {
        var patient = await World.NewPatientAsync();
        var refreshed = await patient.PostAsync("/api/v1/auth/refresh", new { refreshToken = patient.RefreshToken });

        Assert.Equal(200, refreshed.StatusCode);
        Assert.Equal(0, refreshed["memberships"].GetArrayLength());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, refreshed["user"].GetProperty("clinicId").ValueKind);
    }

    [Fact]
    public async Task Creating_a_clinic_user_writes_its_membership()
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());

        var staff = await admin.PostAsync($"/api/v1/admin/clinics/{Clinic.Id}/users", new { phone = "+201000000401", fullName = "Manager", role = "ClinicStaff", isAdmin = true });
        var doctor = await admin.PostAsync($"/api/v1/admin/clinics/{Clinic.Id}/users", new { phone = "+201000000402", fullName = "Dr New", role = "Doctor", nameAr = "د. جديد", nameEn = "Dr New", specialtyId = ReferenceData.GeneralDentistryId });
        Assert.Equal(201, staff.StatusCode);
        Assert.Equal(201, doctor.StatusCode);

        var rows = await World.WithDbAsync(d => d.Memberships.AsNoTracking()
            .Where(m => m.ClinicId == Clinic.Id && (m.User!.Phone == "+201000000401" || m.User.Phone == "+201000000402"))
            .Select(m => new { m.User!.Phone, m.Role, m.IsClinicAdmin })
            .ToListAsync());
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Phone == "+201000000401" && r.Role == UserRole.ClinicStaff && r.IsClinicAdmin);
        Assert.Contains(rows, r => r.Phone == "+201000000402" && r.Role == UserRole.Doctor && !r.IsClinicAdmin);

        // And the account the admin just made signs in to that clinic.
        var created = await World.LoginAsync("+201000000401");
        var clinic = await created.GetAsync("/api/v1/dashboard/clinic");
        Assert.Equal(200, clinic.StatusCode);
        Assert.Equal(Clinic.Id, clinic["id"].GetGuid());
    }
}
