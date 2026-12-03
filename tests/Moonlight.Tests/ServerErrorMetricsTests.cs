using Microsoft.AspNetCore.Http;

using Moonlight.Api.Common;

namespace Moonlight.Tests;

public class ServerErrorMetricsTests
{
    [Fact]
    public async Task Unhandled_exceptions_are_counted_once_and_rethrown()
    {
        var metrics = new ServerErrorMetrics();
        var middleware = new ServerErrorMetricsMiddleware(_ => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(new DefaultHttpContext(), metrics));

        Assert.Equal(1, metrics.UnhandledExceptions);
        Assert.Equal(0, metrics.ServerErrorResponses);
    }

    [Fact]
    public async Task Server_error_responses_are_counted_without_an_exception()
    {
        var metrics = new ServerErrorMetrics();
        var middleware = new ServerErrorMetricsMiddleware(context =>
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(new DefaultHttpContext(), metrics);
        await middleware.InvokeAsync(new DefaultHttpContext(), metrics);

        Assert.Equal(0, metrics.UnhandledExceptions);
        Assert.Equal(2, metrics.ServerErrorResponses);
    }

    [Fact]
    public async Task Success_and_client_error_responses_are_not_counted()
    {
        var metrics = new ServerErrorMetrics();
        var middleware = new ServerErrorMetricsMiddleware(context =>
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(new DefaultHttpContext(), metrics);

        Assert.Equal(0, metrics.UnhandledExceptions);
        Assert.Equal(0, metrics.ServerErrorResponses);
    }
}
