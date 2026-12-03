using System.Net;
using System.Net.Http.Json;

namespace Moonlight.Tests;

public class HealthTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Health_returns_200_when_database_is_reachable()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var response = await factory.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<HealthBody>();
        Assert.Equal("Healthy", body?.Status);
        Assert.Equal("Healthy", body?.Checks["database"]);
        Assert.Equal(0, body?.Errors?.UnhandledExceptions);
        Assert.Equal(0, body?.Errors?.ServerErrorResponses);
    }

    [Fact]
    public async Task Health_returns_503_when_database_is_unreachable()
    {
        await using var factory = new MoonlightApiFactory(
            "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2");
        var response = await factory.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Health_counts_its_own_5xx_responses()
    {
        await using var factory = new MoonlightApiFactory(
            "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2");
        var client = factory.CreateClient();

        await client.GetAsync("/health");
        var second = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        var body = await second.Content.ReadFromJsonAsync<HealthBody>();
        Assert.Equal(1, body?.Errors?.ServerErrorResponses);
    }

    private sealed record HealthBody(string Status, Dictionary<string, string> Checks, HealthErrorCounters Errors);

    private sealed record HealthErrorCounters(long UnhandledExceptions, long ServerErrorResponses);
}
