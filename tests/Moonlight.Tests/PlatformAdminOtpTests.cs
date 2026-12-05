namespace Moonlight.Tests;

// The fixed development code (Auth:FixedOtp, which backend-test sets) opens test accounts only. A platform admin never
// signs in with it on any environment: that account configures every clinic on the platform.
public class PlatformAdminOtpTests(PostgresFixture db)
    : Phase2TestBase(db, new Dictionary<string, string?> { ["Auth:FixedOtp"] = "654321" })
{
    [Fact]
    public async Task The_fixed_otp_never_signs_a_platform_admin_in()
    {
        var admin = await World.NewAdminAsync();
        var anonymous = World.Anonymous();

        var refused = await anonymous.PostAsync("/api/v1/auth/otp/verify", new { phone = admin.Phone, code = "654321" });

        Assert.Equal("OTP_INVALID", refused.Code);

        // The same shortcut still opens an ordinary account, so the refusal above is the platform-admin rule and not a
        // bypass that has simply stopped working.
        var created = await anonymous.PostAsync("/api/v1/auth/otp/verify", new { phone = TestWorld.NewPhone(), code = "654321" });

        Assert.Equal(200, created.StatusCode);
        Assert.Equal("Patient", created["user"].GetProperty("role").GetString());
    }
}
