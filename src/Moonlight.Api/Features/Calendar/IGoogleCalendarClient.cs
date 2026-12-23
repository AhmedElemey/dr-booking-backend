namespace Moonlight.Api.Features.Calendar;

/// <summary>
/// What Google's token endpoint answered for one authorization code. <see cref="RefreshToken"/> is null when Google did
/// not hand one back (it only does on a fresh consent), and <see cref="Subject"/> is the id token's <c>sub</c>.
/// </summary>
public sealed record GoogleTokenResult(string? RefreshToken, string? AccessToken, string? Subject);

/// <summary>
/// The Google Calendar calls this server makes. It is an interface so the whole feature can be built and tested against
/// a fake: the owner's Google Cloud project and OAuth client do not exist yet, and nothing here may depend on them.
/// The real implementation is the only one a deployment gets; tests register their own.
/// </summary>
public interface IGoogleCalendarClient
{
    /// <summary>
    /// Exchanges an authorization code for tokens. Throws <c>CALENDAR_EXCHANGE_FAILED</c> (502) when Google refuses the
    /// code, so the caller can say so in the doctor's own words and store nothing.
    /// </summary>
    Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default);

    /// <summary>
    /// Tells Google to forget the grant behind this refresh token, so disconnecting ends it at Google too and not only
    /// in our table. Best effort by contract: a caller deletes its row whether or not this throws.
    /// </summary>
    Task RevokeAsync(string refreshToken, CancellationToken ct = default);
}
