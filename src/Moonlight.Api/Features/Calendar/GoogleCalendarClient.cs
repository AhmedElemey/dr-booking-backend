using System.Globalization;
using System.Net;
using System.Net.Http.Json;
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
            throw new ApiException(
                ErrorCodes.CalendarExchangeFailed,
                "Google could not be reached, so the calendar was not connected. Try again.",
                "تعذّر الاتصال بـ Google، فلم يتم ربط التقويم. حاول مرة أخرى.")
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
                throw new ApiException(
                    ErrorCodes.CalendarExchangeFailed,
                    "Google refused this connection. Start it again from the doctor's page.",
                    "رفضت Google هذا الربط. ابدأه مرة أخرى من صفحة الطبيب.")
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
            throw new ApiException(ErrorCodes.CalendarExchangeFailed, "Google did not confirm the revocation.", "لم تؤكد Google إلغاء الربط.") { StatusOverride = 502 };
        }
    }

    public async Task<string> EnsureCalendarAsync(string refreshToken, string calendarName, CancellationToken ct = default)
    {
        var access = await AccessTokenAsync(refreshToken, ct);
        using var response = await SendAsync(HttpMethod.Post, "/calendars", access, new { summary = calendarName }, ct);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return Read(json.RootElement, "id") ?? throw Failed();
    }

    public async Task<string> CreateEventAsync(string refreshToken, string calendarId, CalendarEventDraft draft, CancellationToken ct = default)
    {
        var access = await AccessTokenAsync(refreshToken, ct);
        using var response = await SendAsync(HttpMethod.Post, $"/calendars/{Uri.EscapeDataString(calendarId)}/events", access, Body(draft), ct);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return Read(json.RootElement, "id") ?? throw Failed();
    }

    public async Task<string> UpdateEventAsync(string refreshToken, string calendarId, string eventId, CalendarEventDraft draft, CancellationToken ct = default)
    {
        var access = await AccessTokenAsync(refreshToken, ct);
        using var response = await SendAsync(
            HttpMethod.Put,
            $"/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}",
            access,
            Body(draft),
            ct,
            allowGone: true);
        if (!response.IsSuccessStatusCode)
        {
            // The doctor removed the event by hand. Retrying the move would fail forever, so the event is written again.
            return await CreateEventAsync(refreshToken, calendarId, draft, ct);
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return Read(json.RootElement, "id") ?? eventId;
    }

    public async Task<IReadOnlyList<GoogleCalendarEvent>?> ListEventsAsync(string refreshToken, string calendarId, DateTimeOffset from, CancellationToken ct = default)
    {
        var access = await AccessTokenAsync(refreshToken, ct);
        var events = new List<GoogleCalendarEvent>();
        var path = $"/calendars/{Uri.EscapeDataString(calendarId)}/events?maxResults=2500" +
            $"&timeMin={Uri.EscapeDataString(from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))}" +
            $"&fields={Uri.EscapeDataString("nextPageToken,items(id,summary,location,start,end)")}";
        string? page = null;
        do
        {
            var url = page is null ? path : $"{path}&pageToken={Uri.EscapeDataString(page)}";
            using var response = await SendAsync(HttpMethod.Get, url, access, null, ct, allowGone: true);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (json.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (Read(item, "id") is { } id)
                    {
                        events.Add(new GoogleCalendarEvent(id, Read(item, "summary"), Read(item, "location"), ReadTime(item, "start"), ReadTime(item, "end")));
                    }
                }
            }

            page = Read(json.RootElement, "nextPageToken");
        }
        while (!string.IsNullOrEmpty(page));

        return events;
    }

    private static DateTimeOffset? ReadTime(JsonElement item, string name) =>
        item.TryGetProperty(name, out var at) && at.ValueKind == JsonValueKind.Object
            && DateTimeOffset.TryParse(Read(at, "dateTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;

    public async Task DeleteEventAsync(string refreshToken, string calendarId, string eventId, CancellationToken ct = default)
    {
        var access = await AccessTokenAsync(refreshToken, ct);
        using var response = await SendAsync(
            HttpMethod.Delete,
            $"/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}",
            access,
            null,
            ct,
            allowGone: true);
    }

    // The event as Google takes it: the clinic's name, the clinic's address, the visit's own time and an empty
    // description. Nothing a patient wrote is in this object, and that is the point of it.
    private static object Body(CalendarEventDraft draft) => new
    {
        summary = draft.Summary,
        location = draft.Location,
        description = draft.Description,
        start = new { dateTime = draft.StartsAt.ToString("o") },
        end = new { dateTime = draft.EndsAt.ToString("o") },
    };

    private async Task<string> AccessTokenAsync(string refreshToken, CancellationToken ct)
    {
        var settings = options.Value;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["refresh_token"] = refreshToken,
            ["client_id"] = settings.ClientId,
            ["client_secret"] = settings.ClientSecret,
            ["grant_type"] = "refresh_token",
        });

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(settings.TokenEndpoint, form, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw Failed();
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                // invalid_grant is Google saying the grant is gone: the doctor has to connect again, so it is its own
                // exception and the connection is marked broken rather than retried forever.
                throw body.Contains("invalid_grant", StringComparison.Ordinal)
                    ? new GoogleRevokedException("Google revoked the calendar grant.")
                    : Failed();
            }

            using var json = JsonDocument.Parse(body);
            return Read(json.RootElement, "access_token") ?? throw Failed();
        }
    }

    // With allowGone, a 404 or a 410 is handed back for the caller to read instead of being thrown as a failure.
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string accessToken, object? body, CancellationToken ct, bool allowGone = false)
    {
        using var request = new HttpRequestMessage(method, options.Value.CalendarApiBase + path);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw Failed();
        }

        if (!response.IsSuccessStatusCode && !(allowGone && response.StatusCode is (HttpStatusCode.NotFound or HttpStatusCode.Gone)))
        {
            response.Dispose();
            throw Failed();
        }

        return response;
    }

    private static ApiException Failed() =>
        new(ErrorCodes.CalendarSyncFailed, "Google did not accept the calendar write.", "لم تقبل Google الكتابة في التقويم.") { StatusOverride = 502 };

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
