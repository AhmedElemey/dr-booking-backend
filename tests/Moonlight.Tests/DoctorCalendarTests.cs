using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Calendar;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Doctor calendar (doctorCalendarSync): a doctor connects his own Google account from his dashboard account page, and
// the connection belongs to him alone. Every test here runs against the fake Google client: the owner's Google Cloud
// project and OAuth client do not exist yet, so nothing may reach Google.
public class DoctorCalendarTests(PostgresFixture db) : Phase2TestBase(db, CalendarSettings)
{
    private static readonly Dictionary<string, string?> CalendarSettings = new()
    {
        ["Calendar:ClientId"] = "test-client",
        ["Calendar:ClientSecret"] = "test-secret",
        ["Calendar:RedirectUri"] = "https://api.test/api/v1/dashboard/calendar/callback",
    };

    private readonly FakeGoogleCalendarClient _google = new();

    protected override Action<IServiceCollection>? ConfigureServices => services =>
    {
        services.RemoveAll<IGoogleCalendarClient>();
        services.AddSingleton<IGoogleCalendarClient>(_google);
    };

    private const string Root = "/api/v1/dashboard/calendar";

    private static string QueryValue(string url, string key) =>
        url[(url.IndexOf('?') + 1)..].Split('&')
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2 && pair[0] == key)
            .Select(pair => Uri.UnescapeDataString(pair[1]))
            .Single();

    // The browser's way back from Google: no session at all, only the signed state.
    private Task<Resp> CallbackAsync(string code, string state) =>
        World.Anonymous().GetAsync($"{Root}/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");

    private async Task<string> ConnectAndStateAsync(Session session)
    {
        var connect = await session.PostAsync($"{Root}/connect");
        Assert.Equal(200, connect.StatusCode);
        return QueryValue(connect["authorizationUrl"].GetString()!, "state");
    }

    [Fact]
    public async Task Connect_returns_the_google_url_and_the_callback_stores_an_encrypted_token()
    {
        Enable(FeatureKeys.DoctorCalendarSync);

        var connect = await DoctorSession.PostAsync($"{Root}/connect");
        Assert.Equal(200, connect.StatusCode);
        var url = connect["authorizationUrl"].GetString()!;
        Assert.StartsWith("https://accounts.google.com/o/oauth2/v2/auth?", url);

        // One calendar we create, and nothing else in the doctor's Google account: the narrow scope, not calendar.events.
        Assert.Equal("https://www.googleapis.com/auth/calendar.app.created", QueryValue(url, "scope"));
        Assert.Equal("offline", QueryValue(url, "access_type"));
        Assert.Equal("consent", QueryValue(url, "prompt"));
        Assert.Equal("test-client", QueryValue(url, "client_id"));
        Assert.Equal("https://api.test/api/v1/dashboard/calendar/callback", QueryValue(url, "redirect_uri"));

        var callback = await CallbackAsync("code-1", QueryValue(url, "state"));
        Assert.Equal(200, callback.StatusCode);
        Assert.True(callback["connected"].GetBoolean());

        Assert.Equal(1, _google.Calls);
        Assert.Equal("code-1", _google.LastCode);
        Assert.Equal("https://api.test/api/v1/dashboard/calendar/callback", _google.LastRedirectUri);

        // The token is stored encrypted, never in the clear, and the row is the doctor's own.
        var row = await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().FirstAsync(c => c.ClinicId == Clinic.Id && c.DoctorId == Doctor.Id));
        Assert.Equal(Doctor.Id, row.DoctorId);
        Assert.Equal(Clinic.Id, row.ClinicId);
        Assert.Equal("google-subject-1", row.GoogleSubject);
        Assert.NotEqual("refresh-token-1", row.EncryptedRefreshToken);
        Assert.DoesNotContain("refresh-token-1", row.EncryptedRefreshToken);

        var protector = Factory.Services.GetRequiredService<CalendarSecretProtector>();
        Assert.True(protector.TryUnprotect(row.EncryptedRefreshToken, out var plain));
        Assert.Equal("refresh-token-1", plain);

        // No endpoint gives the token back, in any spelling.
        var status = await DoctorSession.GetAsync(Root);
        Assert.Equal(200, status.StatusCode);
        Assert.True(status["connected"].GetBoolean());
        Assert.DoesNotContain("refresh-token-1", status.Body.GetRawText());
        Assert.False(status.Body.TryGetProperty("refreshToken", out _));
    }

    [Fact]
    public async Task A_second_connect_replaces_the_token_on_the_same_row()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        Assert.Equal(200, (await CallbackAsync("code-1", await ConnectAndStateAsync(DoctorSession))).StatusCode);

        _google.Next = new GoogleTokenResult("refresh-token-2", "access-token-2", "google-subject-1");
        Assert.Equal(200, (await CallbackAsync("code-2", await ConnectAndStateAsync(DoctorSession))).StatusCode);

        var rows = await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == Clinic.Id).ToListAsync());
        var row = Assert.Single(rows);
        var protector = Factory.Services.GetRequiredService<CalendarSecretProtector>();
        Assert.True(protector.TryUnprotect(row.EncryptedRefreshToken, out var plain));
        Assert.Equal("refresh-token-2", plain);
    }

    [Fact]
    public async Task Disconnect_deletes_the_row_and_the_events_are_not_ours_to_delete()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        Assert.Equal(200, (await CallbackAsync("code-1", await ConnectAndStateAsync(DoctorSession))).StatusCode);

        var disconnected = await DoctorSession.DeleteAsync(Root);
        Assert.Equal(204, disconnected.StatusCode);

        // Giving the connection up ends the grant at Google too, not only in our table.
        Assert.Equal(new[] { "refresh-token-1" }, _google.Revoked);

        var rows = await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == Clinic.Id).ToListAsync());
        Assert.Empty(rows);

        var status = await DoctorSession.GetAsync(Root);
        Assert.Equal(200, status.StatusCode);
        Assert.False(status["connected"].GetBoolean());

        // Disconnecting twice is not an error: there is nothing left to remove.
        Assert.Equal(204, (await DoctorSession.DeleteAsync(Root)).StatusCode);
    }

    [Fact]
    public async Task A_doctor_taken_off_the_clinic_loses_his_connection_and_the_grant()
    {
        // The team screen is its own switch: taking a doctor off the team is teamManagement, the calendar is the other.
        Enable(FeatureKeys.DoctorCalendarSync, FeatureKeys.TeamManagement);
        Assert.Equal(200, (await CallbackAsync("code-1", await ConnectAndStateAsync(DoctorSession))).StatusCode);

        var removed = await ClinicAdmin.DeleteAsync($"/api/v1/dashboard/team/{Doctor.UserId}");
        Assert.True(removed.StatusCode is 200 or 204, $"the removal answered {removed.StatusCode} {removed.Code}");

        // The doctor row stays, so nothing cascades: the connection has to go with the membership, and the grant too.
        Assert.Empty(await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == Clinic.Id).ToListAsync()));
        Assert.Equal(new[] { "refresh-token-1" }, _google.Revoked);
    }

    [Fact]
    public async Task A_revoke_that_fails_still_removes_the_connection()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        Assert.Equal(200, (await CallbackAsync("code-1", await ConnectAndStateAsync(DoctorSession))).StatusCode);
        _google.FailRevoke = true;

        // The doctor asked for it to go: a failure at Google must not keep his row, and must not answer 500.
        Assert.Equal(204, (await DoctorSession.DeleteAsync(Root)).StatusCode);
        Assert.Empty(await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == Clinic.Id).ToListAsync()));
    }

    [Fact]
    public async Task The_switch_off_refuses_the_routes_and_writes_nothing()
    {
        var status = await DoctorSession.GetAsync(Root);
        Assert.Equal(403, status.StatusCode);
        Assert.Equal(ErrorCodes.FeatureDisabled, status.Code);

        var connect = await DoctorSession.PostAsync($"{Root}/connect");
        Assert.Equal(403, connect.StatusCode);
        Assert.Equal(ErrorCodes.FeatureDisabled, connect.Code);

        // A state issued while the switch was on is not a way in once the clinic has closed it: the callback reads the
        // switch for the clinic the state names, because it carries no session of its own.
        Enable(FeatureKeys.DoctorCalendarSync);
        var state = await ConnectAndStateAsync(DoctorSession);
        Disable(FeatureKeys.DoctorCalendarSync);

        var callback = await CallbackAsync("code-1", state);
        Assert.Equal(403, callback.StatusCode);
        Assert.Equal(ErrorCodes.FeatureDisabled, callback.Code);
        Assert.Equal(0, _google.Calls);
        Assert.Empty(await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == Clinic.Id).ToListAsync()));
    }

    [Fact]
    public async Task Only_a_doctor_connects_his_own_calendar()
    {
        Enable(FeatureKeys.DoctorCalendarSync);

        // Reception is refused the connection outright, and learns nothing about it.
        var staffRead = await Staff.GetAsync(Root);
        Assert.Equal(403, staffRead.StatusCode);
        Assert.Equal(ErrorCodes.Forbidden, staffRead.Code);
        Assert.Equal(403, (await Staff.PostAsync($"{Root}/connect")).StatusCode);
        Assert.Equal(403, (await Staff.DeleteAsync(Root)).StatusCode);

        // A doctor of another clinic connects his own row and never the first doctor's.
        var otherClinic = await World.NewClinicAsync();
        var otherDoctor = await World.NewDoctorAsync(otherClinic);
        var otherUser = await World.WithDbAsync(d => d.Users.FindAsync(otherDoctor.UserId).AsTask());
        var otherSession = await World.LoginAsync(otherUser!);

        Assert.Equal(200, (await CallbackAsync("code-other", await ConnectAndStateAsync(otherSession))).StatusCode);

        var rows = await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == otherClinic.Id).ToListAsync());
        var row = Assert.Single(rows);
        Assert.Equal(otherDoctor.Id, row.DoctorId);
        Assert.Equal(otherClinic.Id, row.ClinicId);
        Assert.Empty(await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == Clinic.Id).ToListAsync()));

        // The first doctor's page still says not connected.
        var mine = await DoctorSession.GetAsync(Root);
        Assert.Equal(200, mine.StatusCode);
        Assert.False(mine["connected"].GetBoolean());
    }

    [Fact]
    public async Task A_failed_exchange_stores_nothing_and_says_so()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        _google.Fail = true;

        var callback = await CallbackAsync("code-1", await ConnectAndStateAsync(DoctorSession));
        Assert.Equal(502, callback.StatusCode);
        Assert.Equal(ErrorCodes.CalendarExchangeFailed, callback.Code);

        var rows = await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == Clinic.Id).ToListAsync());
        Assert.Empty(rows);
    }

    [Fact]
    public async Task A_state_this_server_did_not_sign_is_refused()
    {
        Enable(FeatureKeys.DoctorCalendarSync);

        var refused = await World.Anonymous().GetAsync($"{Root}/callback?code=code-1&state=not-a-state-this-server-wrote");
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal(ErrorCodes.Forbidden, refused.Code);

        // A real state whose signature carries a different byte is refused too: the signature is what carries the
        // authority. The tamper flips a bit of the decoded signature and re-encodes it, because changing the last
        // base64 character can leave the 32 bytes the signature is made of exactly as they were (its last character
        // holds only four meaningful bits), and then nothing was tampered with at all.
        var state = await ConnectAndStateAsync(DoctorSession);
        var separator = state.IndexOf('.');
        var body = state[..separator];
        var signature = CalendarSecretProtector.FromBase64Url(state[(separator + 1)..]);
        var forged = (byte[])signature.Clone();
        forged[0] ^= 0x01;
        Assert.NotEqual(Convert.ToHexString(signature), Convert.ToHexString(forged));
        Assert.Equal(403, (await CallbackAsync("code-1", body + "." + CalendarSecretProtector.Base64Url(forged))).StatusCode);

        var rows = await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == Clinic.Id).ToListAsync());
        Assert.Empty(rows);
        Assert.Equal(0, _google.Calls);
    }

    [Fact]
    public async Task The_doctor_refusing_at_google_is_reported_and_stores_nothing()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        var state = await ConnectAndStateAsync(DoctorSession);

        var denied = await World.Anonymous().GetAsync($"{Root}/callback?error=access_denied&state={Uri.EscapeDataString(state)}");
        Assert.Equal(200, denied.StatusCode);
        Assert.False(denied["connected"].GetBoolean());
        Assert.Equal("denied", denied["error"].GetString());
        Assert.Equal(0, _google.Calls);
        Assert.Empty(await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().Where(c => c.ClinicId == Clinic.Id).ToListAsync()));
    }
}

// Without the owner's OAuth client the feature says so instead of sending the doctor to a URL Google will refuse.
public class DoctorCalendarUnconfiguredTests(PostgresFixture db) : Phase2TestBase(db)
{
    [Fact]
    public async Task Connect_answers_not_configured_until_the_client_is_set()
    {
        Enable(FeatureKeys.DoctorCalendarSync);

        var connect = await DoctorSession.PostAsync("/api/v1/dashboard/calendar/connect");
        Assert.Equal(409, connect.StatusCode);
        Assert.Equal(ErrorCodes.CalendarNotConfigured, connect.Code);

        // The page can still be read: it says the server is not set up yet.
        var status = await DoctorSession.GetAsync("/api/v1/dashboard/calendar");
        Assert.Equal(200, status.StatusCode);
        Assert.False(status["configured"].GetBoolean());
        Assert.False(status["connected"].GetBoolean());
    }
}
