using System.Net;
using System.Net.Http.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// The dev-only reveal hands the login code back in the response. On a staff number that code opens a clinic, not one
// patient's own bookings, so staff numbers are refused it unless Auth:ShowOtpStaffPhones names them. The list is empty
// by default: no staff number sees its code.
public sealed class ShowOtpStaffPhonesTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static Dictionary<string, string?> Settings(params string[] staffPhones)
    {
        var settings = new Dictionary<string, string?> { ["Auth:ShowOtpInResponse"] = "true" };
        for (var i = 0; i < staffPhones.Length; i++)
        {
            settings[$"Auth:ShowOtpStaffPhones:{i}"] = staffPhones[i];
        }

        return settings;
    }

    private static async Task<HttpResponseMessage> RequestAsync(MoonlightApiFactory factory, string phone)
    {
        using var client = factory.CreateClient();
        return await client.PostAsJsonAsync("/api/v1/auth/otp/request", new { phone });
    }

    private static async Task<string?> DevOtpAsync(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.OK
            ? (await response.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["devOtp"]
            : null;

    [Fact]
    public async Task A_patient_number_gets_the_code()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: Settings());

        // A number nobody has signed in with yet has no account, so it holds no role: it is a patient and gets the code.
        var response = await RequestAsync(factory, TestWorld.NewPhone());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(6, (await DevOtpAsync(response))!.Length);
    }

    [Fact]
    public async Task A_doctor_number_gets_no_code_when_the_list_is_empty()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: Settings());
        var world = new TestWorld(factory);
        var clinic = await world.NewClinicAsync("Staff Clinic");
        var doctor = await world.NewDoctorAsync(clinic);
        var phone = await world.WithDbAsync(async d => (await d.Users.AsNoTracking().FirstAsync(u => u.Id == doctor.UserId)).Phone);

        var response = await RequestAsync(factory, phone);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_clinic_admin_gets_no_code_even_though_the_account_itself_is_a_patient()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: Settings());
        var world = new TestWorld(factory);
        var clinic = await world.NewClinicAsync("Staff Clinic");
        // The role lives on the membership here, not on the account: the membership is what makes this number staff.
        var phone = await world.WithDbAsync(async d =>
        {
            var user = new User { Phone = TestWorld.NewPhone(), FullName = "Clinic Admin", Role = UserRole.Patient, CreatedAt = factory.Clock.UtcNow };
            d.Users.Add(user);
            d.Memberships.Add(new Membership { UserId = user.Id, ClinicId = clinic.Id, Role = UserRole.ClinicStaff, IsClinicAdmin = true, CreatedAt = factory.Clock.UtcNow });
            await d.SaveChangesAsync();
            return user.Phone;
        });

        var response = await RequestAsync(factory, phone);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task A_platform_admin_gets_no_code()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: Settings());
        var world = new TestWorld(factory);
        var admin = await world.NewAdminAsync();

        var response = await RequestAsync(factory, admin.Phone);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task A_listed_staff_number_gets_the_code()
    {
        string phone;
        await using (var seed = new MoonlightApiFactory(db.ConnectionString, settings: Settings()))
        {
            var world = new TestWorld(seed);
            var clinic = await world.NewClinicAsync("Staff Clinic");
            var staff = await world.NewStaffAsync(clinic);
            phone = staff.Phone;
        }

        await using var listed = new MoonlightApiFactory(db.ConnectionString, settings: Settings(phone));
        var response = await RequestAsync(listed, phone);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var devOtp = (await DevOtpAsync(response))!;
        // The code handed back is the one that was sent, so it signs in on a test phone.
        Assert.Equal(devOtp, System.Text.RegularExpressions.Regex.Match(
            listed.Sms.Sent.Single(s => s.Phone == phone).Message, @"\b\d{6}\b").Value);
    }
}
