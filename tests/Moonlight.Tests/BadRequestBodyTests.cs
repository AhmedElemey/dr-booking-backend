using System.Net;
using System.Text;
using System.Text.Json;

namespace Moonlight.Tests;

// A request that never became a valid call, an empty body on a JSON endpoint being the common one, is the caller's
// mistake: it answers 400 with the same problem shape as every other refusal, and it does not count as a server error.
public class BadRequestBodyTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    // The anonymous JSON endpoints. logout is authenticated, so an empty body there answers 401 before any parsing.
    private static readonly string[] JsonPosts =
    [
        "/api/v1/auth/otp/request",
        "/api/v1/auth/otp/verify",
        "/api/v1/auth/refresh",
    ];

    private const string OpsToken = "test-ops-token";

    // The 5xx counter lives on the ops endpoint, behind its token.
    private static async Task<int> ServerErrorsAsync(Session session)
    {
        session.Client.DefaultRequestHeaders.Remove("X-Ops-Token");
        session.Client.DefaultRequestHeaders.Add("X-Ops-Token", OpsToken);
        var health = await session.GetAsync("/health/details");
        return health["errors"].GetProperty("sinceStart").GetInt32();
    }

    [Fact]
    public async Task An_empty_body_is_a_400_with_the_usual_problem_and_not_a_server_error()
    {
        await using var factory = new MoonlightApiFactory(
            db.ConnectionString,
            settings: new Dictionary<string, string?> { ["Ops:HealthToken"] = OpsToken });
        var session = new Session(factory.CreateClient());
        var errorsBefore = await ServerErrorsAsync(session);

        foreach (var url in JsonPosts)
        {
            using var empty = new StringContent("", Encoding.UTF8, "application/json");
            using var response = await session.Client.PostAsync(url, empty);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("VALIDATION_FAILED", body.GetProperty("code").GetString());
            Assert.Equal(400, body.GetProperty("status").GetInt32());
            // The two model-state entries an empty body produces ("" and "request") are one field in the answer, not a
            // crash while building it.
            var errors = body.GetProperty("errors");
            var only = Assert.Single(errors.EnumerateObject());
            Assert.Equal("request", only.Name);
        }

        // The hourly alert reads this counter: a caller's malformed body must not raise it.
        Assert.Equal(errorsBefore, await ServerErrorsAsync(session));
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_a_400_too()
    {
        await using var factory = new MoonlightApiFactory(
            db.ConnectionString,
            settings: new Dictionary<string, string?> { ["Ops:HealthToken"] = OpsToken });
        var session = new Session(factory.CreateClient());

        using var notJson = new StringContent("{phone:", Encoding.UTF8, "application/json");
        using var response = await session.Client.PostAsync("/api/v1/auth/otp/request", notJson);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("VALIDATION_FAILED", body.GetProperty("code").GetString());
    }
}
