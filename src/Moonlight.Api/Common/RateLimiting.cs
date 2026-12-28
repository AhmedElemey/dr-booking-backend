using System.Globalization;
using System.Text.Json;
using System.Threading.RateLimiting;

using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Moonlight.Api.Common;

// OTP request limits (spec section 4): 1/min and 5/hour per phone, 20/hour per IP, using the built-in ASP.NET rate limiter.
public static class RateLimiting
{
    private const string OtpRequestPath = "/api/v1/auth/otp/request";
    private const string OtpVerifyPath = "/api/v1/auth/otp/verify";
    private const string ConsoleSessionPath = "/api/v1/console/session";
    private const string ClinicSignupPath = "/api/v1/clinic-signups";
    private const string PhoneItemKey = "moonlight.otp.phone";
    private const string RefusedLinkKey = "moonlight.rate.refused";
    private const string RefusalWaitKey = "moonlight.rate.refusalWait";
    private const string HourWindowPrefix = "moonlight.rate.hour.";
    private const string SignupHourWindowPrefix = "moonlight.rate.signupHour.";
    private const string HourLink = "hour";
    private const string SignupHourLink = "signup-hour";
    private const string IpLink = "ip";

    public static IServiceCollection AddMoonlightRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(_ => { });
        services.AddMemoryCache();
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<RateLimitOptions>>((options, limits) =>
        {
            var l = limits.Value;
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, _) =>
            {
                var seconds = RetryAfterSeconds(context);
                if (seconds is { } value)
                {
                    context.HttpContext.Response.Headers.RetryAfter = value.ToString(CultureInfo.InvariantCulture);
                }

                // Which limit refused, whether that was a phone or an address bucket, and whether the recorded window
                // was there. Nothing that identifies the requester: no number, no address, no path.
                var (link, keyType, found) = Refusal(context.HttpContext);
                context.HttpContext.RequestServices.GetService<ILoggerFactory>()
                    ?.CreateLogger(typeof(RateLimiting))
                    .LogWarning(
                        "Rate limited: refused by {Link}, key {KeyType}, window found={Found}.",
                        link,
                        keyType,
                        found);

                await Problems.WriteAsync(context.HttpContext, ErrorCodes.RateLimited);
            };
            options.GlobalLimiter = Chain(
                ("min", PhoneLimiter("min", l.OtpPerPhonePerMinute, TimeSpan.FromMinutes(1), IsOtpRequest)),
                (HourLink, PhoneLimiter(HourLink, l.OtpPerPhonePerHour, TimeSpan.FromHours(1), IsOtpRequest)),
                ("verify-min", PhoneLimiter("verify-min", l.OtpVerifyPerPhonePerMinute, TimeSpan.FromMinutes(1), IsOtpVerify)),
                ("verify-ip", PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    IsOtpVerify(context.Request)
                        ? RateLimitPartition.GetFixedWindowLimiter($"verify-ip:{context.Connection.RemoteIpAddress}", _ => Window(l.OtpVerifyPerIpPerHour, TimeSpan.FromHours(1)))
                        : RateLimitPartition.GetNoLimiter("none"))),
                ("signup-min", PhoneLimiter("signup-min", l.ClinicSignupPerPhonePerMinute, TimeSpan.FromMinutes(1), IsClinicSignup)),
                (SignupHourLink, PhoneLimiter("signup-hour", l.ClinicSignupPerPhonePerHour, TimeSpan.FromHours(1), IsClinicSignup)),
                // A ceiling, not a guard: the site calls this API from its own server, so a whole day's visitors can share
                // one address. The real limits are the per-phone ones above and the one-request-under-review rule.
                ("signup-ip", PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    IsClinicSignup(context.Request)
                        ? RateLimitPartition.GetFixedWindowLimiter($"signup-ip:{context.Connection.RemoteIpAddress}", _ => Window(l.ClinicSignupPerIpPerHour, TimeSpan.FromHours(1)))
                        : RateLimitPartition.GetNoLimiter("none"))),
                (IpLink, PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    IsOtpRequest(context.Request)
                        ? RateLimitPartition.GetFixedWindowLimiter($"ip:{context.Connection.RemoteIpAddress}", _ => Window(l.OtpPerIpPerHour, TimeSpan.FromHours(1)))
                        : RateLimitPartition.GetNoLimiter("none"))),
                ("console-ip", PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    IsConsoleSignIn(context.Request)
                        ? RateLimitPartition.GetFixedWindowLimiter($"console-ip:{context.Connection.RemoteIpAddress}", _ => Window(l.ConsoleSignInPerIpPerHour, TimeSpan.FromHours(1)))
                        : RateLimitPartition.GetNoLimiter("none"))));
        });
        return services;
    }

    // PartitionedRateLimiter.CreateChained answers with a lease that carries the metadata of a link that did not refuse:
    // with the 1-minute limit first, a refusal by the hour limit still reported Retry-After: 60, so a client that
    // honours the header retried every minute and kept failing for up to an hour. This chain hands back the lease that
    // actually refused, so Retry-After is the window that has to pass. The order is unchanged: the first link that
    // refuses ends the attempt, and every link that did acquire is released.
    public static PartitionedRateLimiter<HttpContext> Chain(params (string Name, PartitionedRateLimiter<HttpContext> Link)[] links) =>
        new FirstRefusalChain(links);

    /// <summary>The link that refused the current request, when one did.</summary>
    public static string? RefusedLink(HttpContext context) => context.Items[RefusedLinkKey] as string;

    /// <summary>
    /// Records when the current hour window started for this phone, and for this address, so a refusal by the hour
    /// limit can answer with the time actually left in that window. The framework's lease reports the window it thinks
    /// it is in, which on the test service came back as 60 seconds for an hour refusal; this measures the window from
    /// the first request we let through, which is the same instant the limiter's window opens.
    /// </summary>
    public static IApplicationBuilder UseOtpHourWindow(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (IsOtpRequest(context.Request) || IsClinicSignup(context.Request))
            {
                // The form and the login keep separate windows: a phone that asked for a code must not spend the form's
                // hour, and the other way round (CS1 review, Dec 28, 2026).
                var prefix = IsClinicSignup(context.Request) ? SignupHourWindowPrefix : HourWindowPrefix;
                var cache = context.RequestServices.GetRequiredService<IMemoryCache>();
                var time = context.RequestServices.GetRequiredService<TimeProvider>();
                var now = time.GetUtcNow();
                if (context.Items[PhoneItemKey] is string phone)
                {
                    StartWindow(cache, prefix + phone, now);
                }

                StartWindow(cache, prefix + "ip:" + context.Connection.RemoteIpAddress, now);
            }

            await next();
        });

    /// <summary>Seconds left in an hour window that started at <paramref name="windowStart"/>.</summary>
    public static int SecondsLeftInHour(DateTimeOffset windowStart, DateTimeOffset now)
    {
        var left = (windowStart + TimeSpan.FromHours(1)) - now;
        return left <= TimeSpan.Zero ? 0 : (int)Math.Ceiling(left.TotalSeconds);
    }

    private static void StartWindow(IMemoryCache cache, string key, DateTimeOffset now)
    {
        if (!cache.TryGetValue(key, out _))
        {
            cache.Set(key, now, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1) });
        }
    }

    // The header the client needs: for a refusal by an hour limit, the time left in that window; otherwise the wait the
    // limiter itself reported.
    private static int? RetryAfterSeconds(OnRejectedContext context)
    {
        var hasLease = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var leaseWait);
        var fromLease = hasLease ? (int)Math.Ceiling(leaseWait.TotalSeconds) : (int?)null;
        var (refused, keyType, _) = Refusal(context.HttpContext);
        if (!IsWindowedLink(refused))
        {
            return fromLease;
        }

        var http = context.HttpContext;
        var cache = http.RequestServices.GetService<IMemoryCache>();
        var time = http.RequestServices.GetService<TimeProvider>();
        if (cache is null || time is null)
        {
            return fromLease;
        }

        if (!cache.TryGetValue(HourWindowKey(http, refused, keyType), out DateTimeOffset started))
        {
            return fromLease;
        }

        // Our own measurement is the answer when we have it: the lease reported the wrong window, so taking the larger
        // of the two would keep the wrong one whenever the framework over-reports.
        var left = SecondsLeftInHour(started, time.GetUtcNow());
        return left > 0 ? left : fromLease;
    }

    /// <summary>The link that refused, whether its key is the phone or the address, and whether the window was recorded.</summary>
    private static (string Link, string KeyType, bool Found) Refusal(HttpContext http)
    {
        var link = RefusedLink(http) ?? "none";
        var keyType = link is HourLink or SignupHourLink && http.Items[PhoneItemKey] is string ? "phone" : "ip";
        var cache = http.RequestServices.GetService<IMemoryCache>();
        var found = cache is not null
            && IsWindowedLink(link)
            && cache.TryGetValue(HourWindowKey(http, link, keyType), out _);
        return (link, keyType, found);
    }

    // The cache key for a window, built from the same normalised value the limiter partitions on: the phone as the
    // capture middleware normalised it, or the address as the limiter reads it.
    private static string HourWindowKey(HttpContext http, string link, string keyType)
    {
        var prefix = link == SignupHourLink ? SignupHourWindowPrefix : HourWindowPrefix;
        return link is HourLink or SignupHourLink && keyType == "phone" && http.Items[PhoneItemKey] is string phone
            ? prefix + phone
            : prefix + "ip:" + http.Connection.RemoteIpAddress;
    }

    // The links whose refusal answers with the time left in the window they recorded.
    private static bool IsWindowedLink(string link) => link is HourLink or SignupHourLink or IpLink;

    // Reads the phone out of the OTP request body (and rewinds it) so the limiter can partition by phone.
    public static IApplicationBuilder UseOtpPhoneCapture(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (IsOtpRequest(context.Request) || IsOtpVerify(context.Request) || IsClinicSignup(context.Request))
            {
                try
                {
                    context.Request.EnableBuffering(bufferThreshold: 8192, bufferLimit: 8192);
                    using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                    if (document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.EnumerateObject().FirstOrDefault(p => p.NameEquals("phone") || p.Name.Equals("phone", StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.String } phone
                        && PhoneNumber.TryNormalize(phone.Value.GetString(), out var e164))
                    {
                        context.Items[PhoneItemKey] = e164;
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
                {
                    // Malformed body: the endpoint itself reports the validation error; only the IP limit applies.
                }
                finally
                {
                    if (context.Request.Body.CanSeek)
                    {
                        context.Request.Body.Position = 0;
                    }
                }
            }

            await next();
        });

    private static PartitionedRateLimiter<HttpContext> PhoneLimiter(string name, int permits, TimeSpan window, Func<HttpRequest, bool> applies) =>
        PartitionedRateLimiter.Create<HttpContext, string>(context =>
            applies(context.Request) && context.Items[PhoneItemKey] is string phone
                ? RateLimitPartition.GetFixedWindowLimiter($"phone-{name}:{phone}", _ => Window(permits, window))
                : RateLimitPartition.GetNoLimiter("none"));

    private static FixedWindowRateLimiterOptions Window(int permits, TimeSpan window) =>
        new() { PermitLimit = permits, Window = window, QueueLimit = 0, AutoReplenishment = true };

    // Every console session route: the password step, the enrolment and the code. One address gets one budget for all of
    // them, so spreading the attempts across the three routes does not multiply it.
    private static bool IsConsoleSignIn(HttpRequest request) =>
        HttpMethods.IsPost(request.Method)
        && request.Path.StartsWithSegments(ConsoleSessionPath, StringComparison.OrdinalIgnoreCase);

    private static bool IsClinicSignup(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) && request.Path.Equals(ClinicSignupPath, StringComparison.OrdinalIgnoreCase);

    private static bool IsOtpRequest(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) && request.Path.Equals(OtpRequestPath, StringComparison.OrdinalIgnoreCase);

    private static bool IsOtpVerify(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) && request.Path.Equals(OtpVerifyPath, StringComparison.OrdinalIgnoreCase);

    private sealed class FirstRefusalChain(IReadOnlyList<(string Name, PartitionedRateLimiter<HttpContext> Link)> links) : PartitionedRateLimiter<HttpContext>
    {
        protected override RateLimitLease AttemptAcquireCore(HttpContext resource, int permitCount)
        {
            // The middleware can ask twice for one request: once to decide and once to acquire. The decision is made
            // once, so the second ask replays it instead of spending another link's permit.
            if (Replay(resource, out var decided))
            {
                return decided;
            }

            var acquired = new List<RateLimitLease>(links.Count);
            foreach (var (name, link) in links)
            {
                var lease = link.AttemptAcquire(resource, permitCount);
                if (!lease.IsAcquired)
                {
                    Release(acquired);
                    Remember(resource, name, lease);
                    return lease;
                }

                acquired.Add(lease);
            }

            return new HeldLeases(acquired);
        }

        protected override async ValueTask<RateLimitLease> AcquireAsyncCore(HttpContext resource, int permitCount, CancellationToken cancellationToken)
        {
            if (Replay(resource, out var decided))
            {
                return decided;
            }

            var acquired = new List<RateLimitLease>(links.Count);
            foreach (var (name, link) in links)
            {
                var lease = await link.AcquireAsync(resource, permitCount, cancellationToken);
                if (!lease.IsAcquired)
                {
                    Release(acquired);
                    Remember(resource, name, lease);
                    return lease;
                }

                acquired.Add(lease);
            }

            return new HeldLeases(acquired);
        }

        private static void Remember(HttpContext resource, string name, RateLimitLease lease)
        {
            resource.Items[RefusedLinkKey] = name;
            resource.Items[RefusalWaitKey] = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : (TimeSpan?)null;
        }

        private static bool Replay(HttpContext resource, out RateLimitLease lease)
        {
            if (resource.Items.TryGetValue(RefusalWaitKey, out var recorded))
            {
                lease = new DecidedRefusal(recorded as TimeSpan?);
                return true;
            }

            lease = null!;
            return false;
        }

        // The refusal this request already got, carrying the same metadata and spending nothing.
        private sealed class DecidedRefusal(TimeSpan? retryAfter) : RateLimitLease
        {
            public override bool IsAcquired => false;

            public override IEnumerable<string> MetadataNames =>
                retryAfter is null ? [] : [MetadataName.RetryAfter.Name];

            public override bool TryGetMetadata(string metadataName, out object? metadata)
            {
                if (retryAfter is { } wait && metadataName == MetadataName.RetryAfter.Name)
                {
                    metadata = wait;
                    return true;
                }

                metadata = null;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
            }
        }

        public override RateLimiterStatistics? GetStatistics(HttpContext resource) => null;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var (_, link) in links)
                {
                    link.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        private static void Release(List<RateLimitLease> leases)
        {
            foreach (var lease in leases)
            {
                lease.Dispose();
            }

            leases.Clear();
        }

        // Every link acquired, held as one lease so a single dispose gives the whole attempt back.
        private sealed class HeldLeases(IReadOnlyList<RateLimitLease> leases) : RateLimitLease
        {
            public override bool IsAcquired => true;

            public override IEnumerable<string> MetadataNames => leases.SelectMany(lease => lease.MetadataNames);

            public override bool TryGetMetadata(string metadataName, out object? metadata)
            {
                foreach (var lease in leases)
                {
                    if (lease.TryGetMetadata(metadataName, out metadata))
                    {
                        return true;
                    }
                }

                metadata = null;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    foreach (var lease in leases)
                    {
                        lease.Dispose();
                    }
                }

                base.Dispose(disposing);
            }
        }
    }
}
