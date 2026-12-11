using Microsoft.Extensions.Options;

namespace Moonlight.Api.Common;

// A platform-wide ceiling on login codes sent per UTC day, on top of the per-phone and per-IP limits. Those two stop one
// number or one address; this one bounds what a real SMS or WhatsApp bill can reach in a day, whatever the source. It is
// a singleton, so each host counts its own day, and the critical log line below is the alert that a human sees: the
// /health body carries the same numbers so the hourly monitor can report them without reading logs.
public sealed class OtpSendBudget(
    TimeProvider clock,
    IOptions<RateLimitOptions> options,
    ILogger<OtpSendBudget> logger)
{
    private readonly object _gate = new();
    private DateOnly _day;
    private int _used;
    private bool _alerted;

    /// <summary>Reserves one send for today, or refuses when the day's budget is spent.</summary>
    public bool TryConsume()
    {
        lock (_gate)
        {
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            if (today != _day)
            {
                _day = today;
                _used = 0;
                _alerted = false;
            }

            var limit = options.Value.OtpDailyTotal;
            if (limit > 0 && _used >= limit)
            {
                if (!_alerted)
                {
                    _alerted = true;
                    logger.LogCritical(
                        "The daily OTP send budget of {Limit} is spent; login codes are refused until {Reset} UTC. Raise RateLimits:OtpDailyTotal deliberately if this is real traffic.",
                        limit,
                        today.AddDays(1));
                }

                return false;
            }

            _used++;
            return true;
        }
    }

    public OtpSendCounts Snapshot()
    {
        lock (_gate)
        {
            var limit = options.Value.OtpDailyTotal;
            var remaining = limit > 0 ? Math.Max(0, limit - _used) : int.MaxValue;
            return new OtpSendCounts(limit, _used, remaining, limit > 0 && _used >= limit);
        }
    }
}

// What /health reports: the ceiling, what today has spent, what is left, and whether codes are being refused.
public sealed record OtpSendCounts(int Limit, int Used, int Remaining, bool Exhausted);
