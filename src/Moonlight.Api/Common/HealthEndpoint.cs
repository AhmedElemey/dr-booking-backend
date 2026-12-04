using System.Threading;

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Moonlight.Api.Common;

public static class HealthEndpoint
{
    // GET /health: anonymous liveness + database check. 200 when healthy, 503 otherwise. The body also carries the
    // server-side error counter, so the hourly monitor can report how many requests have failed, not only that the API
    // still answers.
    public static void MapHealthEndpoint(this WebApplication app) =>
        app.MapGet("/health", async (HealthCheckService health, CancellationToken ct) =>
            {
                var report = await health.CheckHealthAsync(ct);
                var body = new HealthBody(
                    report.Status.ToString(),
                    report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString()),
                    RequestErrors.Snapshot(DateTime.UtcNow));
                return Results.Json(body, statusCode: report.Status == HealthStatus.Unhealthy ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK);
            })
            .AllowAnonymous()
            .WithTags("Ops")
            .WithSummary("Liveness and database check")
            .WithDescription("200 with status Healthy when the API and database are reachable, 503 otherwise. errors.sinceStart and errors.lastHour count 5xx responses.")
            .Produces<HealthBody>(StatusCodes.Status200OK)
            .Produces<HealthBody>(StatusCodes.Status503ServiceUnavailable);

    // Counts every 5xx response this process produced: a total since start and a rolling last-hour figure.
    public static void UseRequestErrorCounting(this WebApplication app) =>
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch
            {
                RequestErrors.Record(DateTime.UtcNow);
                throw;
            }

            if (context.Response.StatusCode >= StatusCodes.Status500InternalServerError)
            {
                RequestErrors.Record(DateTime.UtcNow);
            }
        });

    public sealed record HealthBody(string Status, Dictionary<string, string> Checks, ErrorCounts Errors);
}

// One slot per minute for the last hour; a slot is reused once its minute has passed, so the window needs no timers.
public static class RequestErrors
{
    private const int WindowMinutes = 60;
    private static readonly long[] Counts = new long[WindowMinutes];
    private static readonly long[] Minutes = new long[WindowMinutes];
    private static long _sinceStart;

    public static void Record(DateTime utcNow)
    {
        Interlocked.Increment(ref _sinceStart);
        var minute = utcNow.Ticks / TimeSpan.TicksPerMinute;
        var slot = (int)(minute % WindowMinutes);
        if (Interlocked.Read(ref Minutes[slot]) != minute)
        {
            Interlocked.Exchange(ref Minutes[slot], minute);
            Interlocked.Exchange(ref Counts[slot], 0);
        }

        Interlocked.Increment(ref Counts[slot]);
    }

    public static ErrorCounts Snapshot(DateTime utcNow)
    {
        var minute = utcNow.Ticks / TimeSpan.TicksPerMinute;
        var lastHour = 0L;
        for (var slot = 0; slot < WindowMinutes; slot++)
        {
            if (Interlocked.Read(ref Minutes[slot]) > minute - WindowMinutes)
            {
                lastHour += Interlocked.Read(ref Counts[slot]);
            }
        }

        return new ErrorCounts(Interlocked.Read(ref _sinceStart), lastHour);
    }
}

public sealed record ErrorCounts(long SinceStart, long LastHour);
