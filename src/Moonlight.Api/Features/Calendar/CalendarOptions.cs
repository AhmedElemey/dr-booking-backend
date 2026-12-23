namespace Moonlight.Api.Features.Calendar;

/// <summary>
/// The doctor's Google Calendar (doctorCalendarSync). Every value is deployment configuration, never a clinic's: one
/// OAuth client serves the whole deployment, and a clinic cannot bring its own.
/// </summary>
public sealed class CalendarOptions
{
    public const string Section = "Calendar";

    /// <summary>The OAuth client the owner creates in his Google Cloud project. Empty: the feature answers CALENDAR_NOT_CONFIGURED.</summary>
    public string ClientId { get; set; } = "";

    public string ClientSecret { get; set; } = "";

    /// <summary>
    /// The exact address registered on the OAuth client. Google compares it character for character on both the
    /// authorization request and the code exchange, so it is configuration rather than something built from the request.
    /// </summary>
    public string RedirectUri { get; set; } = "";

    /// <summary>
    /// Where the callback sends the doctor's browser once the exchange is done, usually his account page in the
    /// dashboard, with <c>?calendar=connected</c>, <c>?calendar=denied</c> or <c>?calendar=error</c> appended. Empty: the
    /// callback answers JSON instead, which is what a test and a curl flow want.
    /// </summary>
    public string DashboardRedirectUrl { get; set; } = "";

    /// <summary>
    /// The key the refresh tokens are encrypted with. Empty (the normal case) derives it from <c>Jwt:Key</c>, which every
    /// deployment already has and which is required to be at least 32 characters: the calendar must not need a new
    /// secret set in Render before it can be switched on.
    /// </summary>
    public string SecretKey { get; set; } = "";

    public string AuthorizationEndpoint { get; set; } = "https://accounts.google.com/o/oauth2/v2/auth";

    public string TokenEndpoint { get; set; } = "https://oauth2.googleapis.com/token";

    /// <summary>Where a given-up grant is revoked, so disconnecting really ends it at Google and not only here.</summary>
    public string RevocationEndpoint { get; set; } = "https://oauth2.googleapis.com/revoke";

    /// <summary>Google Calendar's own API root, where the doctor's calendar and its events live.</summary>
    public string CalendarApiBase { get; set; } = "https://www.googleapis.com/calendar/v3";

    /// <summary>
    /// <c>calendar.app.created</c> rather than <c>calendar.events</c>: the design is one calendar we create, called
    /// "Dr-booking", and this scope reaches exactly that calendar and nothing else in the doctor's Google account.
    /// Google classes it as non-sensitive, so the owner does not have to put the OAuth client through verification
    /// before a real clinic can use it; <c>calendar.events</c> would reach every calendar he owns and is sensitive.
    /// </summary>
    public string Scope { get; set; } = "https://www.googleapis.com/auth/calendar.app.created";

    /// <summary>How long a started connection may take between the authorization request and the callback.</summary>
    public int StateMinutes { get; set; } = 15;

    /// <summary>
    /// How often the pusher looks for queued calendar writes. A booking's event lands within this interval plus the push
    /// itself, which is why a minute is the default: sooner costs Google calls for nothing, later is a visit that is not
    /// in the doctor's diary yet.
    /// </summary>
    public int PushIntervalSeconds { get; set; } = 60;

    /// <summary>How many rows one run sends before it goes back to waiting. Every row is one Google call.</summary>
    public int PushBatchSize { get; set; } = 20;

    /// <summary>
    /// How long one claimed row belongs to the run that took it. Long enough for a slow Google call, short enough that a
    /// row whose run died comes back on its own: a lease that runs out is simply due again.
    /// </summary>
    public int PushLeaseSeconds { get; set; } = 300;

    /// <summary>How often the check that repairs what the sync missed runs: once a day.</summary>
    public int ReconcileIntervalHours { get; set; } = 24;

    /// <summary>
    /// How long after a start the first check runs. When it last ran is not stored, so a server that restarts every day
    /// still gets its check; running it twice costs one read per doctor and queues nothing the first run already did.
    /// </summary>
    public int ReconcileFirstDelayMinutes { get; set; } = 10;

    /// <summary>How many days back the daily check looks at a doctor's visits.</summary>
    public int ReconcilePastDays { get; set; } = 7;

    /// <summary>How many days ahead the daily check looks at a doctor's visits.</summary>
    public int ReconcileFutureDays { get; set; } = 30;

    /// <summary>The whole feature is configured: without all three the doctor is told the server is not set up yet.</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(ClientSecret) &&
        !string.IsNullOrWhiteSpace(RedirectUri);
}
