using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Moonlight.Api.Common;

public static class HealthEndpoint
{
    // GET /health: anonymous liveness + database check. 200 when healthy, 503 otherwise. The body also carries the
    // server-side error counter, so the hourly monitor can report how many requests have failed, not only that the API
    // still answers, and the commit and build time this process is running, so a deploy can be named instead of guessed.
    public static void MapHealthEndpoint(this WebApplication app) =>
        app.MapGet("/health", async (HealthCheckService health, RequestErrors errors, OtpSendBudget otpBudget, CancellationToken ct) =>
            {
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
            .WithSummary("Liveness and database check")
            .WithDescription("200 with status Healthy when the API and database are reachable, 503 otherwise. errors.sinceStart and errors.lastHour count 5xx responses, and otp reports the day's login-code budget (limit, used, remaining, exhausted). commit and builtAt name the build this process is running (RENDER_GIT_COMMIT, BUILD_COMMIT, BUILD_TIME).")
            .Produces<HealthBody>(StatusCodes.Status200OK)
            .Produces<HealthBody>(StatusCodes.Status503ServiceUnavailable);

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
