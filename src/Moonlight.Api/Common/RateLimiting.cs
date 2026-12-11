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
            options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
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
}
