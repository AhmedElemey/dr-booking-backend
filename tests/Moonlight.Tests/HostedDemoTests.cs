using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Moonlight.Tests;

public sealed class HostedDemoTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private Dictionary<string, string?> Settings => new()
    {
        ["Demo:SeedSyntheticData"] = "true",
        ["Auth:FixedOtp"] = "654321",
        ["Payments:PublicBaseUrl"] = "https://example.invalid",
        ["Reminders:Enabled"] = "true",
        ["Jobs:Enabled"] = "true",
    };

    [Fact]
    public async Task Hosted_demo_does_not_register_scheduled_outbound_or_console_pull_services()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, "Staging", Settings);
        using var client = factory.CreateClient();
        var names = factory.Services.GetServices<IHostedService>().Select(service => service.GetType().Name).ToArray();
        Assert.DoesNotContain("ReminderBackgroundService", names);
        Assert.DoesNotContain("MaintenanceBackgroundService", names);
        Assert.DoesNotContain("ConsolePullService", names);
    }

    [Fact]
    public async Task The_clinic_signup_form_is_on_in_staging_and_off_elsewhere()
    {
        await using (var staging = new MoonlightApiFactory(db.ConnectionString, "Staging"))
        {
            using (staging.CreateClient())
            {
                Assert.True(Switch(staging, Moonlight.Api.Features.Flags.FeatureKeys.ClinicSignup));
            }
        }

        await using (var production = new MoonlightApiFactory(db.ConnectionString, "Production", new Dictionary<string, string?>
        {
            ["Payments:AllowMock"] = "false",
            ["WhatsApp:AllowMock"] = "false",
        }))
        {
            using (production.CreateClient())
            {
                Assert.False(Switch(production, Moonlight.Api.Features.Flags.FeatureKeys.ClinicSignup));
            }
        }

        await using (var shipped = new MoonlightApiFactory(db.ConnectionString))
        {
            using (shipped.CreateClient())
            {
                Assert.False(Switch(shipped, Moonlight.Api.Features.Flags.FeatureKeys.ClinicSignup));
            }
        }
    }

    private static bool Switch(MoonlightApiFactory factory, string key) =>
        factory.Services.GetRequiredService<Moonlight.Api.Features.Flags.FeatureService>().IsEnabled(key);

    [Theory]
    [InlineData("Staging", "123456")]
    [InlineData("Production", "654321")]
    public async Task Hosted_demo_rejects_public_default_otp_and_production_seed(string environment, string otp)
    {
        var settings = Settings;
        settings["Auth:FixedOtp"] = otp;
        await using var factory = new MoonlightApiFactory(db.ConnectionString, environment, settings);
        Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
    }
}
