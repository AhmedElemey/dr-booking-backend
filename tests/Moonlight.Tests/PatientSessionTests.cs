using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

namespace Moonlight.Tests;

// One phone can be a patient in the app and a doctor in a clinic. What a session may do is decided by the session it
// signed in with, not only by the account's own role (CS0, Dec 28, 2026).
public class PatientSessionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task<string> PhoneAsync(Guid userId) =>
        World.WithDbAsync(d => d.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Phone).FirstAsync());

    // The app's and the website's sign-in: the same code, with the patient session field they send.
    private async Task<(Session Session, Resp Body)> PatientSessionAsync(string phone)
    {
        var client = Factory.CreateClient();
        var body = await new Session(client).PostAsync("/api/v1/auth/otp/verify", new { phone, code = MoonlightApiFactory.FixedOtp, session = "patient" });
        Assert.Equal(200, body.StatusCode);
        var token = body["accessToken"].GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (new Session(client, null, token, body["refreshToken"].GetString()), body);
    }

    [Fact]
    public async Task A_patient_session_of_a_doctor_answers_as_a_patient_with_no_clinic()
    {
        var (patient, body) = await PatientSessionAsync(await PhoneAsync(Doctor.UserId));

        Assert.Equal("Patient", body["user"].GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, body["user"].GetProperty("clinicId").ValueKind);
        Assert.Equal(JsonValueKind.Null, body["user"].GetProperty("doctorId").ValueKind);
        Assert.Empty(body["memberships"].EnumerateArray());

        var me = await patient.GetAsync("/api/v1/me");
        Assert.Equal(200, me.StatusCode);
        Assert.Equal("Patient", me["role"].GetString());
        Assert.Equal(JsonValueKind.Null, me.Body.GetProperty("clinicId").ValueKind);
        Assert.Equal(JsonValueKind.Null, me.Body.GetProperty("doctorId").ValueKind);
    }

    [Fact]
    public async Task A_patient_session_of_a_doctor_cannot_open_the_dashboard()
    {
        var (patient, _) = await PatientSessionAsync(await PhoneAsync(Doctor.UserId));

        var clinic = await patient.GetAsync("/api/v1/dashboard/clinic");
        var reviews = await patient.GetAsync("/api/v1/dashboard/reviews");

        Assert.Equal(403, clinic.StatusCode);
        Assert.Equal(403, reviews.StatusCode);
    }

    [Fact]
    public async Task A_patient_session_cannot_trade_itself_for_a_clinic_session()
    {
        var (patient, _) = await PatientSessionAsync(await PhoneAsync(Doctor.UserId));

        var chosen = await patient.PostAsync("/api/v1/auth/clinic", new { clinicId = Clinic.Id });

        Assert.Equal(403, chosen.StatusCode);
        Assert.Equal("SESSION_NOT_STAFF", chosen.Code);
    }

    [Fact]
    public async Task A_plain_patient_is_still_told_the_clinic_does_not_exist()
    {
        // A patient account that runs no clinic keeps today's answer: a clinic it does not belong to is a 404, not a 403.
        var patient = await World.NewPatientAsync();

        var chosen = await patient.PostAsync("/api/v1/auth/clinic", new { clinicId = Clinic.Id });

        Assert.Equal(404, chosen.StatusCode);
    }

    [Fact]
    public async Task A_refresh_keeps_the_patient_session()
    {
        var (patient, _) = await PatientSessionAsync(await PhoneAsync(Doctor.UserId));

        var refreshed = await patient.PostAsync("/api/v1/auth/refresh", new { refreshToken = patient.RefreshToken });

        Assert.Equal(200, refreshed.StatusCode);
        Assert.Equal("Patient", refreshed["user"].GetProperty("role").GetString());
        Assert.Empty(refreshed["memberships"].EnumerateArray());

        // The refreshed token is a patient session too: it still cannot open a clinic.
        var token = refreshed["accessToken"].GetString()!;
        using var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var chosen = await new Session(client).PostAsync("/api/v1/auth/clinic", new { clinicId = Clinic.Id });
        Assert.Equal(403, chosen.StatusCode);
    }

    [Fact]
    public async Task A_patient_session_of_a_doctor_can_still_book()
    {
        var (patient, _) = await PatientSessionAsync(await PhoneAsync(Doctor.UserId));
        var slot = await SlotAsync(TimeSpan.FromHours(2));

        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id });

        Assert.Equal(201, booked.StatusCode);
    }

    [Fact]
    public async Task Deleting_the_account_from_a_patient_session_of_a_clinic_account_is_refused()
    {
        var (patient, _) = await PatientSessionAsync(await PhoneAsync(Doctor.UserId));

        var deleted = await patient.DeleteAsync("/api/v1/me");

        Assert.Equal(409, deleted.StatusCode);
        Assert.Equal("STAFF_ACCOUNT_IN_PATIENT_SESSION", deleted.Code);
        Assert.True(await World.WithDbAsync(d => d.Users.AnyAsync(u => u.Id == Doctor.UserId && u.IsActive)));
    }

    [Fact]
    public async Task A_dashboard_session_still_answers_with_its_clinic()
    {
        // Nothing of the ordinary sign-in changed: no session field means the account's own session, exactly as before.
        var me = await DoctorSession.GetAsync("/api/v1/me");

        Assert.Equal(200, me.StatusCode);
        Assert.Equal("Doctor", me["role"].GetString());
        Assert.Equal(Clinic.Id, me.Body.GetProperty("clinicId").GetGuid());
    }

    [Fact]
    public async Task An_unknown_session_value_is_refused()
    {
        var response = await World.Anonymous().PostAsync("/api/v1/auth/otp/verify", new { phone = TestWorld.NewPhone(), code = MoonlightApiFactory.FixedOtp, session = "staff" });

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("VALIDATION_FAILED", response.Code);
    }
}
