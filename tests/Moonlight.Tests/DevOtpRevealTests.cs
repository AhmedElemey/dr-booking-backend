using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace Moonlight.Tests;

// Auth:ShowOtpInResponse is the dev-only switch that hands the login code back to a test phone. It is off by default and
// the host refuses to start with it on in Production.
public sealed class DevOtpRevealTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static Dictionary<string, string?> Settings(bool show) => new()
    {
        ["Auth:ShowOtpInResponse"] = show ? "true" : "false",
    };

    [Fact]
    public async Task No_dev_otp_in_the_response_when_the_switch_is_off()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: Settings(false));
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_switch_returns_the_code_that_was_sent_and_it_signs_in()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: Settings(true));
        using var client = factory.CreateClient();
        var phone = TestWorld.NewPhone();

        var response = await client.PostAsJsonAsync("/api/v1/auth/otp/request", new { phone });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var devOtp = (await response.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["devOtp"];
        // The code handed back is the one the SMS carried, not a stand-in: that is what makes it usable on a test phone.
        var message = factory.Sms.Sent.Single(s => s.Phone == phone).Message;
        Assert.Equal(Regex.Match(message, @"\b\d{6}\b").Value, devOtp);

        var signedIn = await client.PostAsJsonAsync("/api/v1/auth/otp/verify", new { phone, code = devOtp });
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
    }

    [Fact]
    public async Task The_host_refuses_to_start_with_the_switch_on_in_production()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, "Production", Settings(true));

        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("ShowOtpInResponse", error.Message);
    }
}
