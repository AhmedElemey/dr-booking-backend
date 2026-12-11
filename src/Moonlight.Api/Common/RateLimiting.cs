using System.Text.Json;
using System.Threading.RateLimiting;

using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Moonlight.Api.Common;

// OTP request limits (spec section 4): 1/min and 5/hour per phone, 20/hour per IP, using the built-in ASP.NET rate limiter.
public static class RateLimiting
{
    private const string OtpRequestPath = "/api/v1/auth/otp/request";
    private const string OtpVerifyPath = "/api/v1/auth/otp/verify";
    private const string ConsoleSessionPath = "/api/v1/console/session";
    private const string PhoneItemKey = "moonlight.otp.phone";

    public static IServiceCollection AddMoonlightRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(_ => { });
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<RateLimitOptions>>((options, limits) =>
        {
            var l = limits.Value;
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                await Problems.WriteAsync(context.HttpContext, ErrorCodes.RateLimited);
            };
            options.GlobalLimiter = Chain(
                PhoneLimiter("min", l.OtpPerPhonePerMinute, TimeSpan.FromMinutes(1), IsOtpRequest),
                PhoneLimiter("hour", l.OtpPerPhonePerHour, TimeSpan.FromHours(1), IsOtpRequest),
                PhoneLimiter("verify-min", l.OtpVerifyPerPhonePerMinute, TimeSpan.FromMinutes(1), IsOtpVerify),
                PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    IsOtpVerify(context.Request)
                        ? RateLimitPartition.GetFixedWindowLimiter($"verify-ip:{context.Connection.RemoteIpAddress}", _ => Window(l.OtpVerifyPerIpPerHour, TimeSpan.FromHours(1)))
                        : RateLimitPartition.GetNoLimiter("none")),
                PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    IsOtpRequest(context.Request)
                        ? RateLimitPartition.GetFixedWindowLimiter($"ip:{context.Connection.RemoteIpAddress}", _ => Window(l.OtpPerIpPerHour, TimeSpan.FromHours(1)))
                        : RateLimitPartition.GetNoLimiter("none")),
                PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    IsConsoleSignIn(context.Request)
                        ? RateLimitPartition.GetFixedWindowLimiter($"console-ip:{context.Connection.RemoteIpAddress}", _ => Window(l.ConsoleSignInPerIpPerHour, TimeSpan.FromHours(1)))
                        : RateLimitPartition.GetNoLimiter("none")));
        });
        return services;
    }

    // PartitionedRateLimiter.CreateChained answers with a lease that carries the metadata of a link that did not refuse:
    // with the 1-minute limit first, a refusal by the hour limit still reported Retry-After: 60, so a client that
    // honours the header retried every minute and kept failing for up to an hour. This chain hands back the lease that
    // actually refused, so Retry-After is the window that has to pass. The order is unchanged: the first link that
    // refuses ends the attempt, and every link that did acquire is released.
    public static PartitionedRateLimiter<HttpContext> Chain(params PartitionedRateLimiter<HttpContext>[] links) =>
        new FirstRefusalChain(links);

    // Reads the phone out of the OTP request body (and rewinds it) so the limiter can partition by phone.
    public static IApplicationBuilder UseOtpPhoneCapture(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (IsOtpRequest(context.Request) || IsOtpVerify(context.Request))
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

    private static bool IsOtpRequest(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) && request.Path.Equals(OtpRequestPath, StringComparison.OrdinalIgnoreCase);

    private static bool IsOtpVerify(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) && request.Path.Equals(OtpVerifyPath, StringComparison.OrdinalIgnoreCase);

    private sealed class FirstRefusalChain(IReadOnlyList<PartitionedRateLimiter<HttpContext>> links) : PartitionedRateLimiter<HttpContext>
    {
        protected override RateLimitLease AttemptAcquireCore(HttpContext resource, int permitCount)
        {
            var acquired = new List<RateLimitLease>(links.Count);
            foreach (var link in links)
            {
                var lease = link.AttemptAcquire(resource, permitCount);
                if (!lease.IsAcquired)
                {
                    Release(acquired);
                    return lease;
                }

                acquired.Add(lease);
            }

            return new HeldLeases(acquired);
        }

        protected override async ValueTask<RateLimitLease> AcquireAsyncCore(HttpContext resource, int permitCount, CancellationToken cancellationToken)
        {
            var acquired = new List<RateLimitLease>(links.Count);
            foreach (var link in links)
            {
                var lease = await link.AcquireAsync(resource, permitCount, cancellationToken);
                if (!lease.IsAcquired)
                {
                    Release(acquired);
                    return lease;
                }

                acquired.Add(lease);
            }

            return new HeldLeases(acquired);
        }

        public override RateLimiterStatistics? GetStatistics(HttpContext resource) => null;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var link in links)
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
