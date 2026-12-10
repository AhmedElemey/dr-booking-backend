using System.Net.Http.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;

using Npgsql;

namespace Moonlight.Tests;

public sealed class DemoOtpRevealTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["Auth:DemoOtpReveal"] = "true",
        ["Auth:FixedOtp"] = "",
    };

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task An_ordinary_server_cannot_start_with_reveal_enabled(string environment)
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, environment, Settings);
        var ex = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("allowed only in Development", ex.Message);
    }

    [Fact]
    public async Task Development_refuses_a_database_not_named_as_a_disposable_fixture()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, "Development", Settings);
        var ex = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("disposable local", ex.Message);
    }

    [Fact]
    public async Task Only_the_synthetic_patient_gets_a_one_time_code_and_it_is_not_sent_to_a_provider()
    {
        var named = new NpgsqlConnectionStringBuilder(db.ConnectionString)
        {
            Host = "127.0.0.1",
            Database = "moonlight_otp_demo_" + Guid.NewGuid().ToString("N"),
        };
        await using var admin = new NpgsqlConnection(db.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{named.Database}\"", admin))
        {
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await using var factory = new MoonlightApiFactory(named.ConnectionString, "Development", Settings) { RecordWhatsApp = true };
            var world = new TestWorld(factory);
            var anon = world.Anonymous();
            const string requestPath = "/api/v1/auth/otp/request";
            const string verifyPath = "/api/v1/auth/otp/verify";
            var phone = DemoOtpReveal.Phone;
            var nonFixture = TestWorld.NewPhone();
            Assert.Equal(403, (await anon.PostAsync(requestPath, new { phone = nonFixture })).StatusCode);
            Assert.Equal(403, (await anon.PostAsync(verifyPath, new { phone = nonFixture, code = "123456" })).StatusCode);
            using var response = await anon.Client.PostAsJsonAsync(requestPath, new { phone });
            Assert.Equal(200, (int)response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var json = await System.Text.Json.JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            var code = json.RootElement.GetProperty("demoCode").GetString();
            Assert.Matches("^[0-9]{6}$", code!);
            Assert.Empty(factory.Sms.Sent);
            Assert.Empty(factory.WhatsApp.Sent);
            Assert.Equal(200, (await anon.PostAsync(verifyPath, new { phone, code })).StatusCode);
            Assert.Equal("OTP_INVALID", (await anon.PostAsync(verifyPath, new { phone, code })).Code);

            await world.WithDbAsync(d => d.Users.Where(u => u.Phone == phone).ExecuteUpdateAsync(update => update.SetProperty(u => u.Role, UserRole.ClinicStaff)));
            Assert.Equal(403, (await anon.PostAsync(requestPath, new { phone })).StatusCode);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{named.Database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
