using System.Text.Json;

using Microsoft.Extensions.Options;

using Moonlight.Api.Common;

namespace Moonlight.Api.Features.Calendar;

/// <summary>
/// The real Google client. It makes exactly one call in this feature today: the code exchange at the end of a
/// connection. Nothing here runs until the owner's OAuth client exists, because the connect route refuses first.
/// </summary>
public sealed class GoogleCalendarClient(HttpClient http, IOptions<CalendarOptions> options) : IGoogleCalendarClient
{
    public async Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default)
    {
        var settings = options.Value;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = settings.ClientId,
            ["client_secret"] = settings.ClientSecret,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
        });

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(settings.TokenEndpoint, form, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ApiException(ErrorCodes.CalendarExchangeFailed, "Google could not be reached, so the calendar was not connected. Try again.")
            {
                StatusOverride = 502,
            };
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                // An expired or already used code, or a redirect that does not match the client's: Google answers 400.
                throw new ApiException(ErrorCodes.CalendarExchangeFailed, "Google refused this connection. Start it again from the doctor's page.")
                {
                    StatusOverride = 502,
                };
            }

            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            return new GoogleTokenResult(Read(root, "refresh_token"), Read(root, "access_token"), Subject(Read(root, "id_token")));
        }
    }

    public async Task RevokeAsync(string refreshToken, CancellationToken ct = default)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshToken });
        using var response = await http.PostAsync(options.Value.RevocationEndpoint, form, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new ApiException(ErrorCodes.CalendarExchangeFailed, "Google did not confirm the revocation.") { StatusOverride = 502 };
        }
    }

    private static string? Read(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The id token's payload, not its signature: it arrived over TLS from Google's own token endpoint a line above, so
    // it is not attacker-supplied, and all this reads is the account's stable subject.
    private static string? Subject(string? idToken)
    {
        if (string.IsNullOrEmpty(idToken))
        {
            return null;
        }

        var parts = idToken.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            using var payload = JsonDocument.Parse(CalendarSecretProtector.FromBase64Url(parts[1]));
            return Read(payload.RootElement, "sub");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}
