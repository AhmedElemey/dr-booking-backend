using System.Net;
using System.Text;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Calendar;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The daily check that repairs what the sync missed (F14.3). It compares the doctor's calendar with his visits and queues
// the difference in the same outbox the bookings use; the pusher sends it.
public class DoctorCalendarReconcilerTests(PostgresFixture db) : Phase2TestBase(db, CalendarSettings)
{
    private static readonly Dictionary<string, string?> CalendarSettings = new()
    {
        ["Calendar:ClientId"] = "test-client",
        ["Calendar:ClientSecret"] = "test-secret",
        ["Calendar:RedirectUri"] = "https://api.test/api/v1/dashboard/calendar/callback",
    };

    // The check walks every clinic's connections, so these tests need a database of their own.
    protected override bool IsolatedDatabase => true;

    private readonly FakeGoogleCalendarClient _google = new();

    protected override Action<IServiceCollection>? ConfigureServices => services =>
    {
        services.RemoveAll<IGoogleCalendarClient>();
        services.AddSingleton<IGoogleCalendarClient>(_google);
    };

    private Task<int> CheckAsync() => Factory.Services.GetRequiredService<DoctorCalendarReconciler>().RunOnceAsync(default);

    private Task<int> PushAsync() => Factory.Services.GetRequiredService<DoctorCalendarPusher>().RunOnceAsync(default);

    private async Task ConnectAsync()
    {
        var protector = Factory.Services.GetRequiredService<CalendarSecretProtector>();
        await World.WithDbAsync(async d =>
        {
            d.DoctorCalendarConnections.Add(new DoctorCalendarConnection
            {
                ClinicId = Clinic.Id,
                DoctorId = Doctor.Id,
                GoogleSubject = "google-subject-1",
                EncryptedRefreshToken = protector.Protect("refresh-token-1"),
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });
    }

    private async Task<Guid> BookAsync(TimeSpan fromNow) =>
        await World.BookAsync(await World.NewPatientAsync(), await SlotAsync(fromNow));

    // A visit whose event reached Google the normal way.
    private async Task<Guid> SyncedVisitAsync(TimeSpan fromNow)
    {
        var id = await BookAsync(fromNow);
        Assert.Equal(1, await PushAsync());
        return id;
    }

    private Task<List<DoctorCalendarOutbox>> WaitingAsync() =>
        World.WithDbAsync(d => d.DoctorCalendarOutbox.AsNoTracking().Where(r => r.SentAt == null).ToListAsync());

    private Task<DoctorCalendarConnection> ConnectionAsync() =>
        World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking().SingleAsync());

    [Fact]
    public async Task A_visit_booked_before_the_doctor_connected_is_written()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        var booked = await BookAsync(TimeSpan.FromHours(3));
        await ConnectAsync();

        Assert.Equal(1, await CheckAsync());

        // It queues and nothing more: the write itself is the pusher's.
        Assert.Empty(_google.Created);
        var row = Assert.Single(await WaitingAsync());
        Assert.Equal((booked, DoctorCalendarEventKind.Upsert, null), (row.AppointmentId, row.Kind, row.EventId));

        // A second check before the pusher ran does not queue the same visit again.
        Assert.Equal(0, await CheckAsync());
        Assert.Equal(1, await PushAsync());
        Assert.Single(_google.Created);
        Assert.Equal(0, await CheckAsync());
    }

    [Fact]
    public async Task A_calendar_that_is_right_queues_nothing()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        await SyncedVisitAsync(TimeSpan.FromHours(3));

        Assert.Equal(0, await CheckAsync());
        Assert.Equal(1, _google.Lists);
        Assert.Empty(await WaitingAsync());
    }

    [Fact]
    public async Task An_event_removed_by_hand_is_written_again()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        await SyncedVisitAsync(TimeSpan.FromHours(3));
        _google.Events.Clear();

        Assert.Equal(1, await CheckAsync());
        Assert.Equal(1, await PushAsync());

        Assert.Equal(2, _google.Created.Count);
        Assert.Empty(_google.Updated);
        Assert.Equal(0, await CheckAsync());
    }

    [Fact]
    public async Task An_event_at_the_wrong_time_is_moved_back_and_not_doubled()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        await SyncedVisitAsync(TimeSpan.FromHours(3));
        var right = _google.Events["event-1"];
        _google.Events["event-1"] = right with { StartsAt = right.StartsAt!.Value.AddDays(-20), EndsAt = right.EndsAt!.Value.AddDays(-20) };

        Assert.Equal(1, await CheckAsync());
        Assert.Equal(1, await PushAsync());

        Assert.Single(_google.Created);
        Assert.Equal("event-1", Assert.Single(_google.Updated).EventId);
        Assert.Equal(right, _google.Events["event-1"]);
    }

    [Fact]
    public async Task A_cancelled_visit_whose_event_is_still_there_is_deleted()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        var booked = await SyncedVisitAsync(TimeSpan.FromHours(3));

        // The cancel never reached the outbox: the status is changed under the save hook's feet.
        await World.WithDbAsync(d => d.Appointments.Where(a => a.Id == booked)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AppointmentStatus.Cancelled)));

        Assert.Equal(1, await CheckAsync());
        var row = Assert.Single(await WaitingAsync());
        Assert.Equal((DoctorCalendarEventKind.Delete, "event-1"), (row.Kind, row.EventId));
        Assert.Equal(1, await PushAsync());
        Assert.Equal("event-1", Assert.Single(_google.Deleted));

        // The event is gone and the visit is cancelled, so there is nothing left to repair.
        Assert.Equal(0, await CheckAsync());
    }

    [Fact]
    public async Task The_doctors_own_events_are_never_touched()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        await SyncedVisitAsync(TimeSpan.FromHours(3));
        _google.Events["his-own"] = new GoogleCalendarEvent("his-own", "Dentists' dinner", null, Now.AddHours(3), Now.AddHours(4));
        _google.Events["his-all-day"] = new GoogleCalendarEvent("his-all-day", null, null, null, null);

        Assert.Equal(0, await CheckAsync());

        Assert.Empty(await WaitingAsync());
        Assert.Empty(_google.Deleted);
        Assert.Contains("his-own", _google.Events.Keys);
    }

    [Fact]
    public async Task Only_the_visits_inside_the_window_are_checked()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        var recent = await BookAsync(TimeSpan.FromHours(3));
        var old = await BookAsync(TimeSpan.FromHours(5));
        var soon = await BookAsync(TimeSpan.FromHours(7));
        var far = await BookAsync(TimeSpan.FromHours(9));
        await MoveSlotAsync(recent, TimeSpan.FromDays(-6));
        await MoveSlotAsync(old, TimeSpan.FromDays(-8));
        await MoveSlotAsync(soon, TimeSpan.FromDays(29));
        await MoveSlotAsync(far, TimeSpan.FromDays(31));
        await ConnectAsync();

        Assert.Equal(2, await CheckAsync());

        Assert.Equal(new[] { recent, soon }.Order(), (await WaitingAsync()).Select(r => r.AppointmentId).Order());
    }

    private Task<int> MoveSlotAsync(Guid appointmentId, TimeSpan fromNow) => World.WithDbAsync(async d =>
    {
        var slotId = await d.Appointments.Where(a => a.Id == appointmentId).Select(a => a.SlotId).SingleAsync();
        return await d.Slots.Where(s => s.Id == slotId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.StartsAt, Now + fromNow)
            .SetProperty(x => x.EndsAt, Now + fromNow + TimeSpan.FromMinutes(30)));
    });

    [Fact]
    public async Task A_visit_sent_while_the_calendar_was_being_read_is_not_written_twice()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        await SyncedVisitAsync(TimeSpan.FromHours(3));

        // A booking lands and is pushed after Google answered: its event is not in the list the check holds.
        _google.AfterList = async () =>
        {
            _google.AfterList = null;
            Factory.Clock.Advance(TimeSpan.FromSeconds(1));
            await SyncedVisitAsync(TimeSpan.FromHours(5));
        };

        Assert.Equal(0, await CheckAsync());
        Assert.Empty(await WaitingAsync());
        Assert.Equal(2, _google.Created.Count);
    }

    [Fact]
    public async Task A_deleted_calendar_is_made_again_with_its_visits()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        await SyncedVisitAsync(TimeSpan.FromHours(3));
        _google.CalendarGone = true;

        Assert.Equal(1, await CheckAsync());
        Assert.Equal("", (await ConnectionAsync()).CalendarId);

        _google.CalendarGone = false;
        Assert.Equal(1, await PushAsync());
        Assert.Equal("calendar-2", (await ConnectionAsync()).CalendarId);
        Assert.Equal(2, _google.Created.Count);
    }

    [Fact]
    public async Task Nothing_runs_while_the_switch_is_off()
    {
        await BookAsync(TimeSpan.FromHours(3));
        await ConnectAsync();
        Disable(FeatureKeys.DoctorCalendarSync);

        Assert.Equal(0, await CheckAsync());
        Assert.Equal(0, _google.Lists);
        Assert.Empty(await WaitingAsync());
    }

    [Fact]
    public async Task The_switch_is_read_for_the_doctors_own_clinic()
    {
        // Two clinics, the platform default off, and only this clinic switched on.
        await World.NewClinicAsync("Another");
        await BookAsync(TimeSpan.FromHours(3));
        await ConnectAsync();
        Disable(FeatureKeys.DoctorCalendarSync);
        Factory.Services.GetRequiredService<ClinicFeatureOverrides>()
            .SetLocal(Clinic.Id, new Dictionary<string, bool> { [FeatureKeys.DoctorCalendarSync] = true });

        Assert.Equal(1, await CheckAsync());
    }

    [Fact]
    public async Task A_doctor_who_paused_the_sync_is_left_alone()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await BookAsync(TimeSpan.FromHours(3));
        await ConnectAsync();
        await World.WithDbAsync(d => d.DoctorCalendarConnections.ExecuteUpdateAsync(s => s.SetProperty(c => c.SyncEnabled, false)));

        Assert.Equal(0, await CheckAsync());
        Assert.Empty(await WaitingAsync());
    }

    [Fact]
    public async Task A_google_outage_queues_nothing_and_a_revoked_grant_marks_the_connection()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        await SyncedVisitAsync(TimeSpan.FromHours(3));

        // An outage is not an empty calendar: reading it as one would write every visit a second time.
        _google.FailWrites = true;
        Assert.Equal(0, await CheckAsync());
        Assert.Empty(await WaitingAsync());
        Assert.True((await ConnectionAsync()).SyncEnabled);

        _google.FailWrites = false;
        _google.GrantGone = true;
        Assert.Equal(0, await CheckAsync());
        var connection = await ConnectionAsync();
        Assert.False(connection.SyncEnabled);
        Assert.NotNull(connection.LastError);
    }
}

// The real client's answers to an event or a calendar that is no longer there, and its paging, against a scripted Google.
public class GoogleCalendarClientGoneTests
{
    private sealed class ScriptedGoogle(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"access"}"""));
            }

            Requests.Add($"{request.Method} {request.RequestUri.PathAndQuery}");
            var (status, body) = answer(request);
            return Task.FromResult(Json(status, body));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static readonly DateTimeOffset At = new(2026, 12, 24, 10, 0, 0, TimeSpan.FromHours(2));

    private static readonly CalendarEventDraft Draft = new("Clinic", "Address", "", At, At.AddMinutes(30));

    private static GoogleCalendarClient Client(ScriptedGoogle google) => new(new HttpClient(google), Options.Create(new CalendarOptions()));

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task An_event_that_is_gone_is_deleted_already_and_a_move_writes_it_again(HttpStatusCode gone)
    {
        var google = new ScriptedGoogle(r => r.Method == HttpMethod.Post ? (HttpStatusCode.OK, """{"id":"new"}""") : (gone, "{}"));

        await Client(google).DeleteEventAsync("refresh", "cal", "old");
        Assert.Equal("new", await Client(google).UpdateEventAsync("refresh", "cal", "old", Draft));
        Assert.Null(await Client(google).ListEventsAsync("refresh", "cal", At));
    }

    [Fact]
    public async Task Any_other_refusal_is_still_a_failure()
    {
        var google = new ScriptedGoogle(_ => (HttpStatusCode.InternalServerError, "{}"));

        await Assert.ThrowsAnyAsync<Exception>(() => Client(google).DeleteEventAsync("refresh", "cal", "old"));
        await Assert.ThrowsAnyAsync<Exception>(() => Client(google).UpdateEventAsync("refresh", "cal", "old", Draft));
        await Assert.ThrowsAnyAsync<Exception>(() => Client(google).ListEventsAsync("refresh", "cal", At));
    }

    [Fact]
    public async Task Every_page_is_read_and_an_all_day_event_has_no_times()
    {
        var google = new ScriptedGoogle(r => (HttpStatusCode.OK, r.RequestUri!.Query.Contains("pageToken=p%2F2")
            ? """{"items":[{"id":"b","start":{"date":"2026-12-24"},"end":{"date":"2026-12-25"}}]}"""
            : """{"nextPageToken":"p/2","items":[{"id":"a","summary":"Clinic","location":"Address","start":{"dateTime":"2026-12-24T08:00:00Z"},"end":{"dateTime":"2026-12-24T10:30:00+02:00"}}]}"""));

        var events = await Client(google).ListEventsAsync("refresh", "cal", At);

        Assert.Equal(2, google.Requests.Count);
        Assert.Contains("timeMin=2026-12-24T08%3A00%3A00Z", google.Requests[0]);
        Assert.Equal(
            [new GoogleCalendarEvent("a", "Clinic", "Address", At, At.AddMinutes(30)), new GoogleCalendarEvent("b", null, null, null, null)],
            events!);
    }
}
