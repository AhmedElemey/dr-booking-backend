using System.Threading.RateLimiting;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

using Moonlight.Api.Common;

namespace Moonlight.Tests;

// The chain the API registers has to answer with the lease that actually refused. With the framework's CreateChained a
// refusal by the hour limit reported the 1-minute limit's Retry-After, so a client that honoured the header retried
// every minute and kept failing for up to an hour.
public class RateLimitChainTests
{
    [Fact]
    public void A_refusal_by_the_hour_limit_carries_the_hour_window_not_the_minute_one()
    {
        var minute = Limiter("minute", permits: 2, window: TimeSpan.FromMilliseconds(200));
        var hour = Limiter("hour", permits: 1, window: TimeSpan.FromHours(1));
        var chain = RateLimiting.Chain(minute, hour);
        var context = new DefaultHttpContext();

        Assert.True(chain.AttemptAcquire(context).IsAcquired);

        // The 1-minute window has turned over, so the minute limit lets this through and the hour limit is the refusal.
        Thread.Sleep(400);

        var lease = chain.AttemptAcquire(context);

        Assert.False(lease.IsAcquired);
        Assert.True(lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter));
        Assert.True(retryAfter > TimeSpan.FromMinutes(30), $"Retry-After was {retryAfter}, which is the minute window, not the hour window that refused");
    }

    [Fact]
    public void A_refusal_by_the_first_limit_carries_its_own_window()
    {
        var minute = Limiter("minute-1", permits: 1, window: TimeSpan.FromMinutes(1));
        var hour = Limiter("hour-1", permits: 5, window: TimeSpan.FromHours(1));
        var chain = RateLimiting.Chain(minute, hour);
        var context = new DefaultHttpContext();

        Assert.True(chain.AttemptAcquire(context).IsAcquired);

        var lease = chain.AttemptAcquire(context);

        Assert.False(lease.IsAcquired);
        Assert.True(lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter));
        Assert.InRange(retryAfter, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void A_lease_from_the_chain_that_acquired_is_acquired_and_releasable()
    {
        var chain = RateLimiting.Chain(
            Limiter("minute-2", permits: 1, window: TimeSpan.FromMinutes(1)),
            Limiter("hour-2", permits: 1, window: TimeSpan.FromHours(1)));

        using (var lease = chain.AttemptAcquire(new DefaultHttpContext()))
        {
            Assert.True(lease.IsAcquired);
        }

        // Disposing the chain's lease has to give the permits back, otherwise one request would spend the budget.
        using var second = chain.AttemptAcquire(new DefaultHttpContext());
        Assert.True(second.IsAcquired);
    }

    private static PartitionedRateLimiter<HttpContext> Limiter(string name, int permits, TimeSpan window) =>
        PartitionedRateLimiter.Create<HttpContext, string>(_ =>
            RateLimitPartition.GetFixedWindowLimiter(name, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = window,
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
}
