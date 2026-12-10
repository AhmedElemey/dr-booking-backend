namespace Moonlight.Tests;

public class SandboxWhatsappOtpTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static Dictionary<string, string?> Settings(string phone) => new()
    {
        ["WhatsApp:Provider"] = "Meta",
        ["WhatsApp:PhoneNumberId"] = "test-sender",
        ["WhatsApp:AccessToken"] = "unit-test-placeholder",
        ["WhatsApp:SandboxOtpEnabled"] = "true",
        ["WhatsApp:SandboxOtpRecipient"] = phone,
        ["WhatsApp:OtpTemplate"] = "sandbox_auth",
        ["WhatsApp:SandboxOtpDailyCap"] = "1",
    };

    [Fact]
    public async Task Budget_and_recipient_gate_apply_across_hosts_and_refusal_preserves_the_code()
    {
        var phone = TestWorld.NewPhone();
        await using var first = new MoonlightApiFactory(db.ConnectionString, "Development", Settings(phone)) { RecordWhatsApp = true };
        await using var second = new MoonlightApiFactory(db.ConnectionString, "Development", Settings(phone)) { RecordWhatsApp = true };
        var sender = new TestWorld(first).Anonymous();
        var otherHost = new TestWorld(second).Anonymous();

        Assert.Equal(403, (await sender.PostAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() })).StatusCode);
        Assert.Equal(204, (await sender.PostAsync("/api/v1/auth/otp/request", new { phone })).StatusCode);
        var sent = Assert.Single(first.WhatsApp.Sent);
        Assert.Equal("sandbox_auth", sent.Template);
        var code = Assert.Single(sent.Parameters);
        var refused = await otherHost.PostAsync("/api/v1/auth/otp/request", new { phone });
        Assert.Equal(429, refused.StatusCode);
        Assert.Equal("WHATSAPP_OTP_DAILY_CAP", refused.Code);
        Assert.Empty(second.WhatsApp.Sent);
        Assert.Empty(second.Sms.Sent);
        if (code != MoonlightApiFactory.FixedOtp)
        {
            Assert.Equal(400, (await sender.PostAsync("/api/v1/auth/otp/verify", new { phone, code = MoonlightApiFactory.FixedOtp })).StatusCode);
        }

        Assert.Equal(200, (await sender.PostAsync("/api/v1/auth/otp/verify", new { phone, code })).StatusCode);
        second.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(204, (await otherHost.PostAsync("/api/v1/auth/otp/request", new { phone })).StatusCode);
    }

    [Theory]
    [InlineData("Staging")]
    [InlineData("Production")]
    public async Task Sandbox_cannot_start_outside_development(string environment)
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, environment, Settings(TestWorld.NewPhone())) { RecordWhatsApp = true };
        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("sandbox OTP requires Development", error.Message, StringComparison.Ordinal);
    }
}
