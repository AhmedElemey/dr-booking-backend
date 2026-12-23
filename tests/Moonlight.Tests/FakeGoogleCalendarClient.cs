using Moonlight.Api.Common;
using Moonlight.Api.Features.Calendar;

namespace Moonlight.Tests;

/// <summary>
/// Stands in for Google until the owner's Cloud project and OAuth client exist. It records what it was asked, so a test
/// can assert on the exact request rather than on a live call, and it can fail on demand to prove a refused exchange
/// stores nothing.
/// </summary>
public sealed class FakeGoogleCalendarClient : IGoogleCalendarClient
{
    public int Calls { get; private set; }

    public string? LastCode { get; private set; }

    public string? LastRedirectUri { get; private set; }

    /// <summary>When set, the exchange is refused the way Google refuses a bad code.</summary>
    public bool Fail { get; set; }

    public GoogleTokenResult Next { get; set; } = new("refresh-token-1", "access-token-1", "google-subject-1");

    /// <summary>The tokens a disconnect asked Google to forget, in order.</summary>
    public List<string> Revoked { get; } = [];

    /// <summary>When set, revoking fails the way a network error would; the row must still go.</summary>
    public bool FailRevoke { get; set; }

    public Task RevokeAsync(string refreshToken, CancellationToken ct = default)
    {
        if (FailRevoke)
        {
            throw new ApiException(ErrorCodes.CalendarExchangeFailed, "Google did not confirm the revocation.") { StatusOverride = 502 };
        }

        Revoked.Add(refreshToken);
        return Task.CompletedTask;
    }

    public Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default)
    {
        Calls++;
        LastCode = code;
        LastRedirectUri = redirectUri;
        if (Fail)
        {
            throw new ApiException(ErrorCodes.CalendarExchangeFailed, "Google refused this connection. Start it again from the doctor's page.")
            {
                StatusOverride = 502,
            };
        }

        return Task.FromResult(Next);
    }
}
