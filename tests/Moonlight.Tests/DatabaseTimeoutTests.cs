using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using Moonlight.Api.Common;

using Npgsql;

namespace Moonlight.Tests;

// A request that runs out of time in the database is load, not a bug: it answers 503 SERVICE_BUSY with a Retry-After, so a
// client waits and comes back instead of reading the 500 as a crash. Every other unhandled exception keeps its 500.
public class DatabaseTimeoutTests
{
    // What Npgsql throws when the pool has no free connection to hand out (PoolingDataSource, after its own 15-second wait).
    private static NpgsqlException PoolExhausted() => new(
        "The connection pool has been exhausted, either raise 'Max Pool Size' (currently 100) or 'Timeout' (currently 15 seconds) in your connection string.",
        new TimeoutException());

    // What a command that ran past Command Timeout throws while it waits for the answer (NpgsqlReadBuffer).
    private static NpgsqlException CommandTimedOut() =>
        new("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"));

    private sealed record Outcome(bool Handled, int Status, string? RetryAfter, string ContentType, JsonElement Body);

    private static async Task<Outcome> HandleAsync(Exception exception)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/v1/dashboard/appointments/queue";
        context.Response.Body = new MemoryStream();

        var handled = await new ApiExceptionHandler(NullLogger<ApiExceptionHandler>.Instance)
            .TryHandleAsync(context, exception, CancellationToken.None);

        context.Response.Body.Position = 0;
        var text = await new StreamReader(context.Response.Body).ReadToEndAsync();
        var retryAfter = context.Response.Headers.RetryAfter.ToString();
        return new Outcome(
            handled,
            context.Response.StatusCode,
            retryAfter.Length == 0 ? null : retryAfter,
            context.Response.ContentType ?? "",
            JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task A_pool_with_no_free_connection_is_a_503_with_Retry_After()
    {
        var outcome = await HandleAsync(PoolExhausted());

        Assert.True(outcome.Handled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, outcome.Status);
        Assert.Equal("application/problem+json", outcome.ContentType);
        // One Npgsql pool window, so the retry lands after the requests ahead of this one have had their own wait.
        Assert.Equal("15", outcome.RetryAfter);
        Assert.Equal("SERVICE_BUSY", outcome.Body.GetProperty("code").GetString());
        Assert.Equal(503, outcome.Body.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(outcome.Body.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(outcome.Body.GetProperty("detail").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(outcome.Body.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task A_command_that_runs_past_its_timeout_is_a_503_too()
    {
        var outcome = await HandleAsync(CommandTimedOut());

        Assert.True(outcome.Handled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, outcome.Status);
        Assert.Equal("15", outcome.RetryAfter);
        Assert.Equal("SERVICE_BUSY", outcome.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_save_that_wrapped_a_timeout_is_a_503_too()
    {
        var outcome = await HandleAsync(new DbUpdateException("An error occurred while saving the entity changes.", CommandTimedOut()));

        Assert.True(outcome.Handled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, outcome.Status);
        Assert.Equal("15", outcome.RetryAfter);
        Assert.Equal("SERVICE_BUSY", outcome.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Any_other_exception_stays_a_500_with_no_Retry_After()
    {
        var outcome = await HandleAsync(new InvalidOperationException("boom"));

        Assert.True(outcome.Handled);
        Assert.Equal(StatusCodes.Status500InternalServerError, outcome.Status);
        Assert.Null(outcome.RetryAfter);
        Assert.Equal("INTERNAL_ERROR", outcome.Body.GetProperty("code").GetString());
        Assert.Equal(500, outcome.Body.GetProperty("status").GetInt32());
    }

    // A database that went away is not a database that ran out of time: it stays a 500 and is read as a fault.
    [Fact]
    public async Task A_database_error_that_is_not_a_timeout_stays_a_500()
    {
        var outcome = await HandleAsync(new NpgsqlException("Exception while reading from stream", new IOException("The connection was reset by the peer.")));

        Assert.True(outcome.Handled);
        Assert.Equal(StatusCodes.Status500InternalServerError, outcome.Status);
        Assert.Null(outcome.RetryAfter);
        Assert.Equal("INTERNAL_ERROR", outcome.Body.GetProperty("code").GetString());
    }

    // The mapping is the database's, not every timeout's: a provider call that ran out of time is left as it is today.
    [Fact]
    public async Task A_timeout_that_did_not_come_from_the_database_stays_a_500()
    {
        var outcome = await HandleAsync(new TimeoutException("The request timed out."));

        Assert.True(outcome.Handled);
        Assert.Equal(StatusCodes.Status500InternalServerError, outcome.Status);
        Assert.Null(outcome.RetryAfter);
        Assert.Equal("INTERNAL_ERROR", outcome.Body.GetProperty("code").GetString());
    }
}
