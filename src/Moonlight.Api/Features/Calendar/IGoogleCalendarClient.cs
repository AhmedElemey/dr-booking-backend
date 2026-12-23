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
/// <summary>Google refused the grant itself (invalid_grant): the connection is broken and the doctor connects again.</summary>
public sealed class GoogleRevokedException(string message) : Exception(message);

/// <summary>One event as Google has it now. An all-day event the doctor wrote himself has no times.</summary>
public sealed record GoogleCalendarEvent(string Id, string? Summary, string? Location, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt);

public interface IGoogleCalendarClient
{
    /// <summary>
    /// Creates the doctor's own calendar and answers its id, or answers the id of the one already there. The name is
    /// «Dr-booking - the clinic's name», so a doctor in two clinics can tell the two calendars apart in his own account.
    /// </summary>
    Task<string> EnsureCalendarAsync(string refreshToken, string calendarName, CancellationToken ct = default);

    Task<string> CreateEventAsync(string refreshToken, string calendarId, CalendarEventDraft draft, CancellationToken ct = default);

    /// <summary>
    /// Moves the event and answers its id. An event the doctor removed by hand is written again, so the id can be a new one.
    /// </summary>
    Task<string> UpdateEventAsync(string refreshToken, string calendarId, string eventId, CalendarEventDraft draft, CancellationToken ct = default);

    /// <summary>
    /// Every event in the doctor's own calendar that ends after <paramref name="from"/>, all pages of it. Answers null
    /// when the calendar itself is gone. It only reads: whose event it is, is the caller's question to answer.
    /// </summary>
    Task<IReadOnlyList<GoogleCalendarEvent>?> ListEventsAsync(string refreshToken, string calendarId, DateTimeOffset from, CancellationToken ct = default);

    /// <summary>Removes the event. An event that is already gone is a success: there is nothing left to remove.</summary>
    Task DeleteEventAsync(string refreshToken, string calendarId, string eventId, CancellationToken ct = default);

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
