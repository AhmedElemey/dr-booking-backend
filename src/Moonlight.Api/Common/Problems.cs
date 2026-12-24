using System.Diagnostics;
using System.Globalization;

using Microsoft.AspNetCore.Diagnostics;

using Npgsql;

namespace Moonlight.Api.Common;

// RFC 7807 application/problem+json with a stable machine `code`.
public static class Problems
{
    public static async Task WriteAsync(
        HttpContext context,
        string code,
        string? detail = null,
        IDictionary<string, string[]>? errors = null,
        IDictionary<string, object?>? extensions = null,
        int? statusOverride = null,
        int? retryAfterSeconds = null)
    {
        var lang = Language.FromRequest(context.Request);
        var status = statusOverride ?? ErrorCodes.StatusOf(code);
        var body = new Dictionary<string, object?>
        {
            // The type URI is an identifier, and it was left pointing at a domain this platform does not use. It now
            // names the request's own host, so a client that logs or de-duplicates on it sees a real address (QA C-09).
            ["type"] = $"{context.Request.Scheme}://{context.Request.Host}/errors/{code.ToLowerInvariant().Replace('_', '-')}",
            ["title"] = ErrorCodes.TitleOf(code, lang),
            ["status"] = status,
            ["code"] = code,
            ["detail"] = detail ?? ErrorCodes.DetailOf(code, lang),
            ["traceId"] = Activity.Current?.Id ?? context.TraceIdentifier,
        };
        if (errors is { Count: > 0 })
        {
            body["errors"] = errors;
        }

        if (extensions is not null)
        {
            foreach (var (key, value) in extensions)
            {
                body[key] = value;
            }
        }

        if (retryAfterSeconds is { } seconds)
        {
            // Seconds until the caller may come back. It travels in the standard header rather than the body, so a client
            // that already handles 429/503 waits without knowing this code.
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(body, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json");
    }
}

public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is ApiException api)
        {
            var lang = Language.FromRequest(httpContext.Request);
            await Problems.WriteAsync(httpContext, api.Code, api.DetailIn(lang), api.ErrorsIn(lang), api.Extensions, api.StatusOverride);
            return true;
        }

        // The request never became a valid call: an empty body on a [FromBody] parameter, a body that is not JSON, a
        // body over the size limit, a content type the endpoint does not take. That is the caller's mistake, not ours,
        // so it answers with the framework's status (400 or 413) and never reaches the 5xx counter the alerts read.
        if (BadRequestBody(exception) is { } refused)
        {
            logger.LogWarning("Refused {Method} {Path}: {Reason}", httpContext.Request.Method, httpContext.Request.Path, refused.Detail);
            await Problems.WriteAsync(httpContext, ErrorCodes.ValidationFailed, refused.Detail, statusOverride: refused.Status);
            return true;
        }

        // The database ran out of time on this request: the pool had no free connection to hand it, or a command ran past
        // its timeout. That is load, not a bug, so it answers 503 with a Retry-After and the client waits and comes back,
        // instead of a 500 it cannot tell apart from a crash. Every other unhandled exception keeps the 500 below.
        if (IsDatabaseTimeout(exception))
        {
            logger.LogWarning(exception, "Database timeout for {Method} {Path}", httpContext.Request.Method, httpContext.Request.Path);
            await Problems.WriteAsync(httpContext, ErrorCodes.ServiceBusy, retryAfterSeconds: RetryAfterSeconds);
            return true;
        }

        logger.LogError(exception, "Unhandled exception for {Method} {Path}", httpContext.Request.Method, httpContext.Request.Path);
        await Problems.WriteAsync(httpContext, ErrorCodes.InternalError);
        return true;
    }

    // The shapes a body that never became a call arrives in: the framework's own refusal, a JSON reader failure, or the
    // formatter's. Each keeps its status when it has one and is a 400 otherwise.
    private static (int Status, string Detail)? BadRequestBody(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case BadHttpRequestException bad:
                    return (bad.StatusCode, bad.Message);
                case System.Text.Json.JsonException json:
                    return (StatusCodes.Status400BadRequest, json.Message);
                case InvalidDataException invalid:
                    return (StatusCodes.Status400BadRequest, invalid.Message);
            }
        }

        return null;
    }

    // One Npgsql pool window: Npgsql's own wait for a free connection is 15 seconds by default, so a client that comes
    // back after this has let the requests it was queued behind finish their own wait, instead of re-joining the same
    // queue immediately and taking a slot from the request ahead of it.
    private const int RetryAfterSeconds = 15;

    // Npgsql answers both a pool with no free connection and a command that ran past its timeout with an NpgsqlException
    // whose inner exception is a TimeoutException (PoolingDataSource, NpgsqlReadBuffer, NpgsqlTimeout), and EF Core wraps
    // the same thing in a DbUpdateException, so the chain is walked rather than the top exception read. A timeout that did
    // not come out of the database (an HTTP client call to a provider, say) is left alone: it is not this pattern.
    private static bool IsDatabaseTimeout(Exception exception)
    {
        var database = false;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is NpgsqlException)
            {
                database = true;
            }
            else if (database && current is TimeoutException)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>RFC 7807 problem details with a stable machine-readable <c>code</c> (documentation type for Swagger).</summary>
public sealed record ApiProblem(
    string Type,
    string Title,
    int Status,
    string Code,
    string Detail,
    string TraceId,
    IDictionary<string, string[]>? Errors,
    string? Feature = null);
