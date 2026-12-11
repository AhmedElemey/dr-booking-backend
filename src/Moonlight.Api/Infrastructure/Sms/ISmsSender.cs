using System.Text.RegularExpressions;

using Moonlight.Api.Common;

namespace Moonlight.Api.Infrastructure.Sms;

public interface ISmsSender
{
    Task SendAsync(string phone, string message, CancellationToken ct = default);
}

// Development / staging stub: the message is written to the log, with the login code masked. The code is the account, and
// anyone who can read the deployment's logs would otherwise hold it, which is exactly what "an unlisted staff number
// never sees its code" is meant to prevent. The rest of the line is kept as it was.
public sealed partial class LoggingSmsSender(ILogger<LoggingSmsSender> logger) : ISmsSender
{
    [GeneratedRegex(@"\b\d{4}(\d{2})\b")]
    private static partial Regex SixDigitRun();

    public Task SendAsync(string phone, string message, CancellationToken ct = default)
    {
        logger.LogInformation("SMS (stub) to {Phone}: {Message}", PhoneNumber.Mask(phone), SixDigitRun().Replace(message, "****$1"));
        return Task.CompletedTask;
    }
}
