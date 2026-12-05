using System.Net;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Catalog;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The console routes sit on the clinic's real tables, are served only where they have their own key, and never answer
// without a console session.
public class ConsoleEndpointTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static Dictionary<string, string?> WithKey() => new() { ["Console:Jwt:Key"] = "console-test-key-console-test-key-32" };

    [Fact]
    public void The_catalog_covers_every_feature_key()
    {
        var catalog = FeatureCatalog.All.Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();

        Assert.Equal(FeatureKeys.All.OrderBy(k => k, StringComparer.Ordinal).ToArray(), catalog);
    }

    [Fact]
    public async Task A_console_route_needs_a_console_session()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKey());
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/console/audit");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Without_a_key_the_console_routes_are_not_served()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/console/audit");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // The key that serves the routes has to be the key that signs and validates the sessions: one setting, not two.
    [Fact]
    public async Task The_documented_key_configures_the_console_it_serves()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKey());
        var options = factory.Services.GetRequiredService<IOptions<ConsoleOptions>>().Value;

        Assert.True(options.IsConfigured);
        Assert.Equal("console-test-key-console-test-key-32", options.JwtKey);
    }

    [Fact]
    public async Task The_flat_key_setting_is_still_accepted()
    {
        await using var factory = new MoonlightApiFactory(
            db.ConnectionString,
            settings: new() { ["Console:JwtKey"] = "console-test-key-console-test-key-32" });
        var options = factory.Services.GetRequiredService<IOptions<ConsoleOptions>>().Value;

        Assert.True(options.IsConfigured);
    }

    [Fact]
    public async Task Without_a_key_the_console_has_no_signing_key()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var options = factory.Services.GetRequiredService<IOptions<ConsoleOptions>>().Value;

        Assert.False(options.IsConfigured);
    }
}
