using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;

namespace Moonlight.Tests;

// QA C-01: the console created a clinic with the phone "123" and the site then showed a number nobody can call. The
// console's clinic form is the only door to a new clinic, so the phone is checked there, and a landline is still a phone.
public class ClinicPhoneValidationTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static object Draft(string name, string phone) => new
    {
        nameAr = "عيادة",
        nameEn = name,
        addressAr = "شارع",
        addressEn = "Street",
        city = "Cairo",
        phone,
    };

    [Fact]
    public async Task A_clinic_whose_phone_is_not_a_number_is_refused()
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());

        var refused = await admin.PostAsync("/api/v1/admin/clinics", Draft("QA Console Clinic", "123"));

        Assert.Equal(400, refused.StatusCode);
        Assert.Equal("VALIDATION_FAILED", refused.Code);
        Assert.True(refused.Body.GetProperty("errors").TryGetProperty("phone", out var phone), "the phone field carries the reason");
        Assert.Contains("valid Egyptian phone number", phone[0].GetString());
        Assert.Equal(0, await World.WithDbAsync(d => d.Clinics.CountAsync(c => c.NameEn == "QA Console Clinic")));
    }

    [Theory]
    [InlineData("0221234567", "+20221234567")] // Cairo landline
    [InlineData("+20221111111", "+20221111111")] // what the other tests use
    [InlineData("01012345678", "+201012345678")] // a mobile
    [InlineData("03 412 3456", "+2034123456")] // Alexandria, written the way a person writes it
    public async Task A_landline_or_a_mobile_is_accepted_and_stored_in_one_shape(string typed, string stored)
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());

        var created = await admin.PostAsync("/api/v1/admin/clinics", Draft("Phone Clinic " + typed, typed));

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(stored, created["phone"].GetString());
        Assert.Equal(stored, await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.NameEn == "Phone Clinic " + typed)).ContinueWith(t => t.Result.Phone));
    }

    // The helper the clinic form leans on, on its own.
    [Theory]
    [InlineData("123", false)]
    [InlineData("abc", false)]
    [InlineData("", false)]
    [InlineData("01012345678", true)]
    [InlineData("0221234567", true)]
    public void The_clinic_phone_normalizer_says_which_strings_are_numbers(string typed, bool ok) =>
        Assert.Equal(ok, PhoneNumber.TryNormalizeClinic(typed, out _));
}
