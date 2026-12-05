using System.Net;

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
}
