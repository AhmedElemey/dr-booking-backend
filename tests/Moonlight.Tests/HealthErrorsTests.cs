using System.Net;
using System.Net.Http.Json;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Common;

namespace Moonlight.Tests;

// The 5xx counter behind /health/details: the total since start, a rolling last hour built from one-minute slots, and
// the numbers the hourly monitor reads off the endpoint. /health itself is liveness only now, so the counters live
// behind the ops token.
public class HealthErrorsTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static readonly DateTime Start = new(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);

    private const string OpsToken = "test-ops-token";

    // A client that reads the ops endpoint the way the hourly monitor does.
    private static HttpClient Ops(MoonlightApiFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ops-Token", OpsToken);
        return client;
    }

    private static Dictionary<string, string?> WithOpsToken => new() { ["Ops:HealthToken"] = OpsToken };

    [Fact]
    public void Errors_in_the_same_minute_are_added_up()
    {
        var errors = new RequestErrors();
        errors.Record(Start);
        errors.Record(Start.AddSeconds(30));

        var snapshot = errors.Snapshot(Start.AddSeconds(45));

        Assert.Equal(2L, snapshot.SinceStart);
        Assert.Equal(2L, snapshot.LastHour);
    }

    [Fact]
    public void A_slot_that_comes_round_again_starts_from_zero()
    {
        var errors = new RequestErrors();
        errors.Record(Start);
        errors.Record(Start);

        // One window later the same slot is reused, so the two errors from the first minute must be gone.
        var later = Start.AddMinutes(60);
        errors.Record(later);

        var snapshot = errors.Snapshot(later);
        Assert.Equal(3L, snapshot.SinceStart);
        Assert.Equal(1L, snapshot.LastHour);
    }

    [Fact]
    public void An_error_older_than_an_hour_is_not_counted()
    {
        var errors = new RequestErrors();
        errors.Record(Start);

        Assert.Equal(1L, errors.Snapshot(Start.AddMinutes(59)).LastHour);
        Assert.Equal(0L, errors.Snapshot(Start.AddMinutes(60)).LastHour);
        Assert.Equal(1L, errors.Snapshot(Start.AddMinutes(60)).SinceStart);
    }

    [Fact]
    public async Task Health_reports_the_counters()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithOpsToken);
        var client = Ops(factory);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/details")).StatusCode);

        var body = await client.GetFromJsonAsync<Body>("/health/details");
        Assert.NotNull(body);
        Assert.NotNull(body!.Errors);
        Assert.True(body.Errors.SinceStart >= 0);
        Assert.True(body.Errors.LastHour >= 0);
    }

    [Fact]
    public async Task A_success_or_a_client_error_is_not_counted()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithOpsToken);
        var client = Ops(factory);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/no-such-route")).StatusCode);

        // Neither a 2xx nor a 404 is a 5xx, so the next read must still report a clean counter.
        var body = await client.GetFromJsonAsync<Body>("/health/details");
        Assert.NotNull(body);
        Assert.Equal(0L, body!.Errors.SinceStart);
        Assert.Equal(0L, body.Errors.LastHour);
    }

    [Fact]
    public async Task A_failed_request_is_counted()
    {
        await using var factory = new MoonlightApiFactory(
            "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2",
            settings: WithOpsToken,
            configureServices: HealthTests.WithoutFeatureRefresher);
        var client = Ops(factory);

        // The database is unreachable, so the check answers 503 - a 5xx the middleware counts. The count is written
        // after the handler returns, so the first response still reports zeros in its own body; the second one reports it.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/details")).StatusCode);

        var second = await client.GetAsync("/health/details");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        var body = await second.Content.ReadFromJsonAsync<Body>();
        Assert.NotNull(body);
        Assert.True(body!.Errors.SinceStart >= 1);
        Assert.True(body.Errors.LastHour >= 1);
    }

    [Fact]
    public async Task An_unhandled_exception_is_a_500_and_is_counted_exactly_once()
    {
        await using var factory = new MoonlightApiFactory(
            db.ConnectionString,
            settings: WithOpsToken,
            configureServices: services => services.AddControllers().AddApplicationPart(typeof(ThrowingTestController).Assembly));
        var client = Ops(factory);

        var before = await client.GetFromJsonAsync<Body>("/health/details");
        Assert.NotNull(before);

        using var boom = await client.GetAsync("/test-only/throw");
        Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);

        var after = await client.GetFromJsonAsync<Body>("/health/details");
        Assert.NotNull(after);
        Assert.Equal(before!.Errors.SinceStart + 1, after!.Errors.SinceStart);
        Assert.Equal(before.Errors.LastHour + 1, after.Errors.LastHour);
    }

    private sealed record Body(string Status, Dictionary<string, string> Checks, Counters Errors);

    private sealed record Counters(long SinceStart, long LastHour);
}

// Test-only endpoint, registered only by the test above. It does not exist in the shipped API.
[ApiController]
[AllowAnonymous]
[Route("test-only/throw")]
public sealed class ThrowingTestController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => throw new InvalidOperationException("test-only failure");
}

// A business error is answered with a 4xx by the exception handler, so it is not a server failure. The booking that loses
// the slot race gets 409 SLOT_TAKEN through an ApiException, and the counter behind /health must not move.
public sealed class BookingConflictErrorCountTests(PostgresFixture db)
    : AppointmentTestBase(db, new Dictionary<string, string?> { ["Ops:HealthToken"] = "test-ops-token" })
{
    [Fact]
    public async Task A_slot_taken_conflict_is_not_counted_as_an_error()
    {
        var slot = await World.NewSlotAsync(Doctor, TimeSpan.FromDays(1));
        var first = await World.NewPatientAsync();
        var second = await World.NewPatientAsync();

        var before = await CountersAsync();
        await World.BookAsync(first, slot);

        var conflict = await second.PostAsync("/api/v1/appointments", new { slotId = slot.Id });
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal("SLOT_TAKEN", conflict.Code);

        var after = await CountersAsync();
        Assert.Equal(before, after);
    }

    private async Task<(long SinceStart, long LastHour)> CountersAsync()
    {
        // The counters are on the ops endpoint now, behind the token.
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ops-Token", "test-ops-token");
        var body = await client.GetFromJsonAsync<HealthBodyWithErrors>("/health/details");
        Assert.NotNull(body);
        Assert.Equal("Healthy", body!.Status);
        return (body.Errors.SinceStart, body.Errors.LastHour);
    }

    private sealed record HealthBodyWithErrors(string Status, Dictionary<string, string> Checks, Counters Errors);

    private sealed record Counters(long SinceStart, long LastHour);
}
