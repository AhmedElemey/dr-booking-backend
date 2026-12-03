using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Moonlight.Api.Common;

public static class HealthEndpoint
{
    // GET /health: anonymous liveness + database check + in-process error counters.
    // 200 when healthy, 503 otherwise. The counters reset when the host restarts.
    public static void MapHealthEndpoint(this WebApplication app) =>
        app.MapGet("/health", async (HealthCheckService health, ServerErrorMetrics errors, CancellationToken ct) =>
            {
                var report = await health.CheckHealthAsync(ct);
                var body = new HealthBody(
                    report.Status.ToString(),
                    report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString()),
                    new HealthErrorCounters(errors.UnhandledExceptions, errors.ServerErrorResponses));
                return Results.Json(body, statusCode: report.Status == HealthStatus.Unhealthy ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK);
            })
            .AllowAnonymous()
            .WithTags("Ops")
            .WithSummary("Liveness, database check and error counters")
            .WithDescription("200 with status Healthy when the API and database are reachable, 503 otherwise. The error counters reset when the host restarts.")
            .Produces<HealthBody>(StatusCodes.Status200OK)
            .Produces<HealthBody>(StatusCodes.Status503ServiceUnavailable);

    public sealed record HealthBody(string Status, Dictionary<string, string> Checks, HealthErrorCounters Errors);

    public sealed record HealthErrorCounters(long UnhandledExceptions, long ServerErrorResponses);
}
