using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;

namespace Moonlight.Tests;

public class OtpSendBudgetTests
{
    private static OtpSendBudget Budget(TestClock clock, int limit) =>
        new(clock, Options.Create(new RateLimitOptions { OtpDailyTotal = limit }), NullLogger<OtpSendBudget>.Instance);

    [Fact]
    public void The_platform_ceiling_refuses_codes_once_it_is_spent()
    {
        var clock = new TestClock();
        var budget = Budget(clock, 2);

        Assert.True(budget.TryConsume());
        Assert.True(budget.TryConsume());
        Assert.False(budget.TryConsume());

        var counts = budget.Snapshot();
        Assert.Equal(2, counts.Limit);
        Assert.Equal(2, counts.Used);
        Assert.Equal(0, counts.Remaining);
        Assert.True(counts.Exhausted);
    }

    [Fact]
    public void A_new_utc_day_starts_with_a_full_ceiling_again()
    {
        var clock = new TestClock();
        var budget = Budget(clock, 1);

        Assert.True(budget.TryConsume());
        Assert.False(budget.TryConsume());

        clock.Advance(TimeSpan.FromDays(1));

        Assert.True(budget.TryConsume());
        Assert.Equal(1, budget.Snapshot().Used);
    }

    [Fact]
    public void Zero_turns_the_ceiling_off()
    {
        var clock = new TestClock();
        var budget = Budget(clock, 0);

        for (var i = 0; i < 50; i++)
        {
            Assert.True(budget.TryConsume());
        }

        Assert.False(budget.Snapshot().Exhausted);
    }
}
