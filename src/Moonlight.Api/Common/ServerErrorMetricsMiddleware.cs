namespace Moonlight.Api.Common;

// Counts each request once: as an unhandled exception when one escapes downstream,
// otherwise as a server-error response when the final status is 5xx. Registered inside
// the exception handler, so a thrown request is counted here and rethrown, never double
// counted as a 500 response.
public sealed class ServerErrorMetricsMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ServerErrorMetrics metrics)
    {
        try
        {
            await next(context);
        }
        catch
        {
            metrics.TrackUnhandledException();
            throw;
        }

        if (context.Response.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            metrics.TrackServerErrorResponse();
        }
    }
}
