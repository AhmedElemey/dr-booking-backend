using Npgsql;

namespace Moonlight.Api.Features.Auth;

// A synthetic demo fixture only. Never send or reveal a code for an arbitrary phone number.
public sealed class DemoOtpReveal
{
    public const string Phone = "+201000000099";

    public static void RequireIsolatedConfiguration(WebApplicationBuilder builder, string connectionString)
    {
        if (!builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException("Auth:DemoOtpReveal is allowed only in Development.");
        }

        var db = new NpgsqlConnectionStringBuilder(connectionString);
        if ((db.Host is not "127.0.0.1" and not "::1") || db.Database?.StartsWith("moonlight_otp_demo_", StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException("Auth:DemoOtpReveal needs a disposable local moonlight_otp_demo_* database.");
        }

        if (!string.IsNullOrEmpty(builder.Configuration["Auth:FixedOtp"])
            || !string.IsNullOrEmpty(builder.Configuration["WhatsApp:AccessToken"])
            || !string.IsNullOrEmpty(builder.Configuration["Fcm:ServiceAccountJson"])
            || builder.Configuration.GetValue("Jobs:Enabled", true)
            || builder.Configuration.GetValue("Reminders:Enabled", true))
        {
            throw new InvalidOperationException("Auth:DemoOtpReveal cannot run with a fixed bypass, external messaging credentials, or background jobs.");
        }
    }
}
