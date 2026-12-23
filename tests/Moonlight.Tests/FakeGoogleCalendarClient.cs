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

    /// <summary>The calendars created, in order, by the name the queue asked for.</summary>
    public List<string> Calendars { get; } = [];

    /// <summary>Every event created, as the exact draft that went out. The privacy test reads these.</summary>
    public List<CalendarEventDraft> Created { get; } = [];

    /// <summary>Every event moved, with the id that was moved.</summary>
    public List<(string EventId, CalendarEventDraft Draft)> Updated { get; } = [];

    /// <summary>Every event deleted, by id.</summary>
    public List<string> Deleted { get; } = [];

    /// <summary>Runs once, while the next create or move is on the wire: after Google took it and before it answers.</summary>
    public Func<Task>? DuringWrite { get; set; }

    private async Task<string> AnswerAsync(string eventId)
    {
        if (DuringWrite is { } during)
        {
            DuringWrite = null;
            await during();
        }

        return eventId;
    }

    /// <summary>When set, every calendar write fails the way a Google outage would.</summary>
    public bool FailWrites { get; set; }

    /// <summary>When set, Google says the grant is gone (invalid_grant).</summary>
    public bool GrantGone { get; set; }

    public Task<string> EnsureCalendarAsync(string refreshToken, string calendarName, CancellationToken ct = default)
    {
        Guard();
        Calendars.Add(calendarName);
        return Task.FromResult($"calendar-{Calendars.Count}");
    }

    public Task<string> CreateEventAsync(string refreshToken, string calendarId, CalendarEventDraft draft, CancellationToken ct = default)
    {
        Guard();
        Created.Add(draft);
        return AnswerAsync($"event-{Created.Count}");
    }

    public Task<string> UpdateEventAsync(string refreshToken, string calendarId, string eventId, CalendarEventDraft draft, CancellationToken ct = default)
    {
        Guard();
        Updated.Add((eventId, draft));
        return AnswerAsync(eventId);
    }

    public Task DeleteEventAsync(string refreshToken, string calendarId, string eventId, CancellationToken ct = default)
    {
        Guard();
        Deleted.Add(eventId);
        return Task.CompletedTask;
    }

    private void Guard()
    {
        if (GrantGone)
        {
            throw new GoogleRevokedException("Google revoked the calendar grant.");
        }

        if (FailWrites)
        {
            throw new ApiException(ErrorCodes.CalendarSyncFailed, "Google did not accept the calendar write.") { StatusOverride = 502 };
        }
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
