using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Calendar;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The pusher that sends the queued calendar writes (F14.3). It claims with FOR UPDATE SKIP LOCKED, so two instances of
// the API can run at once; a row that fails never stops the batch; and nothing runs when the switch is off.
public class DoctorCalendarPusherTests(PostgresFixture db) : Phase2TestBase(db, CalendarSettings)
{
    private static readonly Dictionary<string, string?> CalendarSettings = new()
    {
        ["Calendar:ClientId"] = "test-client",
        ["Calendar:ClientSecret"] = "test-secret",
        ["Calendar:RedirectUri"] = "https://api.test/api/v1/dashboard/calendar/callback",
    };

    // The pusher claims every clinic's rows, so these tests need a database of their own: on the shared one they would
    // send the rows another test class left behind.
    protected override bool IsolatedDatabase => true;

    private readonly FakeGoogleCalendarClient _google = new();

    protected override Action<IServiceCollection>? ConfigureServices => services =>
    {
        services.RemoveAll<IGoogleCalendarClient>();
        services.AddSingleton<IGoogleCalendarClient>(_google);
    };

    private DoctorCalendarPusher Pusher => Factory.Services.GetRequiredService<DoctorCalendarPusher>();

    // A connection the doctor already made: the pusher's own tests are about sending, not about connecting.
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

    // Each visit needs its own time: one doctor cannot hold two overlapping slots.
    private async Task<Guid> BookAsync(TimeSpan fromNow)
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(fromNow);
        return await World.BookAsync(patient, slot);
    }

    // The appointment is the whole key here, not the clinic: the two-clinic test asks about a row another clinic owns,
    // and this class runs on a database of its own, so there is no other test's row to find.
    private Task<List<DoctorCalendarOutbox>> OutboxAsync(Guid appointmentId) =>
        World.WithDbAsync(d => d.DoctorCalendarOutbox.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.AppointmentId == appointmentId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync());

    [Fact]
    public async Task Two_pushers_claiming_at_the_same_moment_do_not_take_the_same_row()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        var first = await BookAsync(TimeSpan.FromHours(3));
        var second = await BookAsync(TimeSpan.FromHours(5));

        using var one = Factory.Services.CreateScope();
        using var two = Factory.Services.CreateScope();
        var dbOne = ContextOf(one);
        var dbTwo = ContextOf(two);

        // The first claim holds its row locks until its transaction ends, which is exactly what a slow Google call does.
        await using var txOne = await dbOne.Database.BeginTransactionAsync();
        var claimedByOne = await Pusher.ClaimAsync(dbOne, 1, [Clinic.Id], default);
        var claimedByTwo = await Pusher.ClaimAsync(dbTwo, 2, [Clinic.Id], default);

        var held = Assert.Single(claimedByOne);
        Assert.Contains(held.AppointmentId, new[] { first, second });

        // The second pusher stepped over the locked row instead of waiting for it or taking it as well.
        var takenByTwo = Assert.Single(claimedByTwo);
        Assert.NotEqual(held.Id, takenByTwo.Id);
        Assert.Equal(held.AppointmentId == first ? second : first, takenByTwo.AppointmentId);

        await txOne.RollbackAsync();
    }

    [Fact]
    public async Task A_due_row_is_sent_and_marked()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        var booked = await BookAsync(TimeSpan.FromHours(3));

        Assert.Equal(1, await Pusher.RunOnceAsync(default));

        Assert.Single(_google.Created);
        var row = Assert.Single(await OutboxAsync(booked));
        Assert.NotNull(row.SentAt);
        Assert.Equal("event-1", row.EventId);
    }

    [Fact]
    public async Task Nothing_is_sent_when_the_switch_is_off()
    {
        // The switch is off, so the doctor connected but nothing is queued for sending by the pusher.
        await ConnectAsync();
        var booked = await BookAsync(TimeSpan.FromHours(3));

        Assert.Equal(0, await Pusher.RunOnceAsync(default));

        Assert.Empty(_google.Created);
        var row = Assert.Single(await OutboxAsync(booked));
        Assert.Null(row.SentAt);
        Assert.Equal(0, row.Attempts);
    }

    [Fact]
    public async Task A_cancel_while_the_row_is_claimed_writes_nothing()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        var booked = await BookAsync(TimeSpan.FromHours(3));

        // The pusher claims the row, so the row is leased and out with it.
        using var scope = Factory.Services.CreateScope();
        var db = ContextOf(scope);
        var claimed = Assert.Single(await Pusher.ClaimAsync(db, 1, [Clinic.Id], default));

        // The visit is cancelled while that write is on the wire. The queue reuses the unsent row, so the row now says
        // Delete while the pusher still holds the older state.
        Assert.Equal(200, (await Staff.PostAsync($"/api/v1/dashboard/appointments/{booked}/cancel")).StatusCode);

        var queue = scope.ServiceProvider.GetRequiredService<DoctorCalendarQueue>();
        Assert.False(await queue.PushAsync(claimed, default));

        // Nothing is written for a cancelled visit, and the row that became a Delete is still there to be finished.
        Assert.Empty(_google.Created);
        var row = Assert.Single(await OutboxAsync(booked));
        Assert.Equal((DoctorCalendarEventKind.Delete, null), (row.Kind, row.SentAt));

        Assert.Equal(1, await Pusher.RunOnceAsync(default));
        Assert.Empty(_google.Deleted);
        Assert.NotNull(Assert.Single(await OutboxAsync(booked)).SentAt);
    }

    [Fact]
    public async Task An_upsert_left_behind_for_a_cancelled_visit_writes_nothing_and_goes()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        var booked = await BookAsync(TimeSpan.FromHours(3));

        // The visit is cancelled without its row changing, the way a check that raced the cancellation leaves it.
        await World.WithDbAsync(d => d.Appointments.Where(a => a.Id == booked)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AppointmentStatus.Cancelled)));

        Assert.Equal(1, await Pusher.RunOnceAsync(default));
        Assert.Empty(_google.Created);
        Assert.Empty(await OutboxAsync(booked));
    }

    [Fact]
    public async Task A_cancel_while_google_answers_still_goes_out()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        var booked = await BookAsync(TimeSpan.FromHours(3));
        _google.DuringWrite = async () =>
            Assert.Equal(200, (await Staff.PostAsync($"/api/v1/dashboard/appointments/{booked}/cancel")).StatusCode);

        Assert.Equal(0, await Pusher.RunOnceAsync(default));
        var row = Assert.Single(await OutboxAsync(booked));
        Assert.Equal((DoctorCalendarEventKind.Delete, "event-1", null), (row.Kind, row.EventId, row.SentAt));

        Assert.Equal(1, await Pusher.RunOnceAsync(default));
        Assert.Equal("event-1", Assert.Single(_google.Deleted));
    }

    [Fact]
    public async Task A_move_while_google_answers_still_goes_out()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        var booked = await BookAsync(TimeSpan.FromHours(3));
        var later = await SlotAsync(TimeSpan.FromHours(6));

        // A move keeps the kind (Upsert), so the kind alone would not notice it.
        _google.DuringWrite = () => World.WithDbAsync(async d =>
        {
            (await d.Appointments.FirstAsync(a => a.Id == booked)).SlotId = later.Id;
            return await d.SaveChangesAsync();
        });

        Assert.Equal(0, await Pusher.RunOnceAsync(default));
        Assert.Null(Assert.Single(await OutboxAsync(booked)).SentAt);

        Assert.Equal(1, await Pusher.RunOnceAsync(default));
        Assert.Single(_google.Created);
        var (eventId, draft) = Assert.Single(_google.Updated);
        Assert.Equal("event-1", eventId);
        Assert.Equal(later.StartsAt, draft.StartsAt.UtcDateTime);
    }

    [Fact]
    public async Task A_failed_row_does_not_stop_the_others_and_the_batch_is_retried()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        var first = await BookAsync(TimeSpan.FromHours(3));
        var second = await BookAsync(TimeSpan.FromHours(5));

        // Google is down: both rows fail, each keeps its attempt and its reason, and the run answers none done.
        _google.FailWrites = true;
        Assert.Equal(0, await Pusher.RunOnceAsync(default));
        Assert.Equal(1, Assert.Single(await OutboxAsync(first)).Attempts);
        Assert.Equal(1, Assert.Single(await OutboxAsync(second)).Attempts);

        // Google is back and the backoff has passed: the same two rows go out on the next run.
        _google.FailWrites = false;
        await World.WithDbAsync(async d =>
        {
            await d.DoctorCalendarOutbox
                .Where(r => r.ClinicId == Clinic.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.NextAttemptAt, Now));
            return 0;
        });

        Assert.Equal(2, await Pusher.RunOnceAsync(default));
        Assert.Equal(2, _google.Created.Count);
        Assert.NotNull(Assert.Single(await OutboxAsync(first)).SentAt);
        Assert.NotNull(Assert.Single(await OutboxAsync(second)).SentAt);
    }

    [Fact]
    public async Task A_row_whose_doctor_disconnected_is_dropped_for_good()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        var booked = await BookAsync(TimeSpan.FromHours(3));

        // The doctor disconnects after the booking queued its write.
        await World.WithDbAsync(async d =>
        {
            await d.DoctorCalendarConnections.Where(c => c.ClinicId == Clinic.Id).ExecuteDeleteAsync();
            return 0;
        });

        Assert.Equal(1, await Pusher.RunOnceAsync(default));

        // The row is gone from the database, not merely skipped: it does not come back when a lease runs out.
        Assert.Empty(await OutboxAsync(booked));
        Assert.Empty(_google.Created);
    }

    [Fact]
    public async Task A_clinic_switched_on_from_the_console_is_sent_while_the_platform_default_stays_off()
    {
        await ConnectAsync();
        var ours = await BookAsync(TimeSpan.FromHours(3));

        // A second clinic, with its own doctor, connection and booking, stays off.
        var other = await World.NewClinicAsync("Other clinic");
        var otherDoctor = await World.NewDoctorAsync(other);
        var protector = Factory.Services.GetRequiredService<CalendarSecretProtector>();
        await World.WithDbAsync(async d =>
        {
            d.DoctorCalendarConnections.Add(new DoctorCalendarConnection
            {
                ClinicId = other.Id,
                DoctorId = otherDoctor.Id,
                GoogleSubject = "google-subject-2",
                EncryptedRefreshToken = protector.Protect("refresh-token-2"),
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });
        var otherSlot = await World.NewSlotAsync(otherDoctor, TimeSpan.FromHours(4));
        var otherPatient = await World.NewPatientAsync();
        var theirs = await World.BookAsync(otherPatient, otherSlot);

        // The platform default is off; one clinic is switched on the way the console does it: an override row in the
        // database, then the cache the pusher reads reloaded from it. A SetLocal alone would be dropped by the next
        // refresh, which reads the database and finds no row.
        var overrides = Factory.Services.GetRequiredService<ClinicFeatureOverrides>();
        await World.WithDbAsync(async d =>
        {
            d.ClinicFeatureOverrides.Add(new ClinicFeatureOverride
            {
                ClinicId = Clinic.Id,
                Key = FeatureKeys.DoctorCalendarSync,
                Enabled = true,
                UpdatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });
        await overrides.RefreshAsync();
        Assert.True(overrides.Get(Clinic.Id, FeatureKeys.DoctorCalendarSync) == true);

        Assert.Equal(1, await Pusher.RunOnceAsync(default));

        Assert.NotNull(Assert.Single(await OutboxAsync(ours)).SentAt);
        var waiting = Assert.Single(await OutboxAsync(theirs));
        Assert.Null(waiting.SentAt);
        Assert.Single(_google.Created);
    }

    private static MoonlightDbContext ContextOf(IServiceScope scope)
    {
        scope.ServiceProvider.GetRequiredService<ClinicScope>().CrossClinic();
        return scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
    }
}
