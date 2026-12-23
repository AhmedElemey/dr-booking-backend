namespace Moonlight.Api.Domain;

/// <summary>
/// One doctor's own Google Calendar connection. The doctor connects his own Google account once, from his account page
/// in the dashboard, and from then on the visits he is booked for are written into his calendar: one direction only,
/// from us to Google. Nothing a patient wrote is ever part of it.
/// The refresh token is stored encrypted and is never returned by any endpoint and never logged; a connection whose
/// token Google has revoked keeps its row, says so in <see cref="LastError"/>, and the doctor connects again.
/// </summary>
public class DoctorCalendarConnection
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid DoctorId { get; set; }

    /// <summary>
    /// The Google account's stable subject (the <c>sub</c> of its id token), not its address: the connection says which
    /// account granted it without keeping an email nobody needs.
    /// </summary>
    public string GoogleSubject { get; set; } = "";

    /// <summary>
    /// The refresh token, encrypted with the calendar key (see <c>CalendarSecretProtector</c>). It is the one secret in
    /// this row, and it never leaves the server: no endpoint reads it back, and nothing writes it to a log.
    /// </summary>
    public string EncryptedRefreshToken { get; set; } = "";

    /// <summary>
    /// The calendar the events are written to. Empty until the sync creates the doctor's own "Dr-booking" calendar, which
    /// is why an empty value is not an error: a connection that was just granted has not written anything yet.
    /// </summary>
    public string CalendarId { get; set; } = "";

    /// <summary>The doctor's own switch: he can stop the sync without giving up the connection.</summary>
    public bool SyncEnabled { get; set; } = true;

    /// <summary>When the sync last ran for this connection and finished.</summary>
    public DateTime? LastSyncedAt { get; set; }

    /// <summary>
    /// Why the connection is broken, in the doctor's own screen's words. Set when Google refuses the token
    /// (<c>invalid_grant</c>) and cleared by a new connection. The booking itself never fails because of it.
    /// </summary>
    public string? LastError { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
