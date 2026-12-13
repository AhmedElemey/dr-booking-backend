using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Moonlight.Api.Common;

public static class HealthEndpoint
{
    // GET /health: anonymous liveness + database check. 200 when healthy, 503 otherwise, and nothing else: the body
    // says whether the API and its database answer, which is all a load balancer, an uptime probe or a stranger needs.
    // The diagnostics that used to ride along (the error counters, the day's OTP budget, the commit and build time)
    // named the internal state of the deployment to anyone who asked, so they moved to /health/details.
    public static void MapHealthEndpoint(this WebApplication app)
    {
        app.MapGet("/health", async (HealthCheckService health, CancellationToken ct) =>
            {
                var report = await health.CheckHealthAsync(ct);
                var body = new LivenessBody(
                    report.Status.ToString(),
                    report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString()));
                return Results.Json(body, statusCode: report.Status == HealthStatus.Unhealthy ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK);
            })
            .AllowAnonymous()
            .WithTags("Ops")
            .WithSummary("Liveness and database check")
            .WithDescription("200 with status Healthy when the API and database are reachable, 503 otherwise. Nothing about the deployment itself is published here; see GET /health/details.")
            .Produces<LivenessBody>(StatusCodes.Status200OK)
            .Produces<LivenessBody>(StatusCodes.Status503ServiceUnavailable);

        // GET /health/details: the same check plus the server-side error counter, the OTP budget and the build this
        // process is running. Ops-only: it answers 404 unless the request carries X-Ops-Token equal to the configured
        // Ops:HealthToken, and 404 when no token is configured, so a deployment that never sets one publishes nothing.
        app.MapGet("/health/details", async (HttpContext context, HealthCheckService health, RequestErrors errors, OtpSendBudget otpBudget, IConfiguration configuration, CancellationToken ct) =>
            {
                if (!OpsTokenMatches(context, configuration)) return Results.NotFound();
                var report = await health.CheckHealthAsync(ct);
                var body = new HealthBody(
                    report.Status.ToString(),
                    report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString()),
                    errors.Snapshot(DateTime.UtcNow),
                    otpBudget.Snapshot(),
                    Build.Commit,
                    Build.BuiltAt);
                return Results.Json(body, statusCode: report.Status == HealthStatus.Unhealthy ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK);
            })
            .AllowAnonymous()
            .WithTags("Ops")
            .WithSummary("Liveness, error counters and build, for the ops monitor")
            .WithDescription("404 unless X-Ops-Token matches the configured Ops:HealthToken (and always 404 when that setting is empty). Otherwise the same status code and checks as /health, plus errors (5xx counts), otp (the day's login-code budget) and commit/builtAt.")
            .Produces<HealthBody>(StatusCodes.Status200OK)
            .Produces<HealthBody>(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status404NotFound);
    }

    // A plain, constant-time comparison: the token is a shared secret, so the answer must not leak how much of it
    // matched. An unset token closes the endpoint rather than opening it.
    private static bool OpsTokenMatches(HttpContext context, IConfiguration configuration)
    {
        var expected = configuration["Ops:HealthToken"];
        if (string.IsNullOrEmpty(expected)) return false;
        var given = context.Request.Headers["X-Ops-Token"].ToString();
        if (given.Length == 0) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(given),
            Encoding.UTF8.GetBytes(expected));
    }

    // Counts every 5xx response this host produced: a total since start and a rolling last-hour figure. The counter is a
    // singleton, so each host instance starts from zero and a test can own its own. Register it before UseExceptionHandler
    // so it reads the status the handler writes: an exception the handler turns into a 4xx (SLOT_TAKEN, NOT_FOUND, ...) is
    // not a server error and is not counted.
    public static void UseRequestErrorCounting(this WebApplication app) =>
        app.Use(async (context, next) =>
        {
            var errors = context.RequestServices.GetRequiredService<RequestErrors>();
            try
            {
                await next(context);
            }
            catch
            {
                errors.Record(DateTime.UtcNow);
                throw;
            }

            if (context.Response.StatusCode >= StatusCodes.Status500InternalServerError)
            {
                errors.Record(DateTime.UtcNow);
            }
        });

    public sealed record LivenessBody(string Status, Dictionary<string, string> Checks);

    public sealed record HealthBody(string Status, Dictionary<string, string> Checks, ErrorCounts Errors, OtpSendCounts Otp, string Commit, DateTimeOffset? BuiltAt);
}

// One slot per minute for the last hour; a slot is reused once its minute has passed, so the window needs no timers.
public sealed class RequestErrors
{
    private const int WindowMinutes = 60;
    private readonly long[] _counts = new long[WindowMinutes];
    private readonly long[] _minutes = new long[WindowMinutes];
    private long _sinceStart;

    public void Record(DateTime utcNow)
    {
        Interlocked.Increment(ref _sinceStart);
        var minute = utcNow.Ticks / TimeSpan.TicksPerMinute;
        var slot = (int)(minute % WindowMinutes);
        if (Interlocked.Read(ref _minutes[slot]) != minute)
        {
            Interlocked.Exchange(ref _minutes[slot], minute);
            Interlocked.Exchange(ref _counts[slot], 0);
        }

        Interlocked.Increment(ref _counts[slot]);
    }

    public ErrorCounts Snapshot(DateTime utcNow)
    {
        var minute = utcNow.Ticks / TimeSpan.TicksPerMinute;
        var lastHour = 0L;
        for (var slot = 0; slot < WindowMinutes; slot++)
        {
            if (Interlocked.Read(ref _minutes[slot]) > minute - WindowMinutes)
            {
                lastHour += Interlocked.Read(ref _counts[slot]);
            }
        }

        return new ErrorCounts(Interlocked.Read(ref _sinceStart), lastHour);
    }
}

public sealed record ErrorCounts(long SinceStart, long LastHour);
