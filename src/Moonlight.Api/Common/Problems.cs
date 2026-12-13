using System.Diagnostics;

using Microsoft.AspNetCore.Diagnostics;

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
        int? statusOverride = null)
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
            await Problems.WriteAsync(httpContext, api.Code, api.Detail, api.Errors, api.Extensions, api.StatusOverride);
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
