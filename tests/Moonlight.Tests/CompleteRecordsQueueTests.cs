using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// D-04: closing a visit as Completed records the arrival and the start it never went through, so "وصل العيادة" and
// "مع الطبيب" stay accurate for a clinic that does not use the queue, and a check-in or a start that really happened
// keeps its own time.
public class CompleteRecordsQueueTests(PostgresFixture db) : Phase2TestBase(db, new Dictionary<string, string?> { ["Jwt:AccessTokenMinutes"] = "2880" })
{
    // The pinned clock can be hours behind the real one and tokens are checked against the real clock, so they get a
    // long lifetime here. Fixed at 12:00 Cairo so the +2h/+3h slots never cross the clinic-local midnight.
    protected override DateTimeOffset? PinnedNow
    {
        get
        {
            var cairoNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Cairo);
            var noon = new DateTime(cairoNow.Year, cairoNow.Month, cairoNow.Day, 12, 0, 0, DateTimeKind.Unspecified);
            return new DateTimeOffset(noon, Cairo.GetUtcOffset(noon));
        }
    }

    private Task<Appointment> LoadAsync(Guid id) =>
        World.WithDbAsync(d => d.Appointments.AsNoTracking().FirstAsync(a => a.Id == id));

    [Fact]
    public async Task Completing_straight_from_confirmed_records_the_check_in_and_the_start()
    {
        var patient = await World.NewPatientAsync();
        var id = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(2)));
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        var closedAt = Now;

        var done = await Staff.PostAsync($"{Dash(id)}/complete");

        Assert.Equal(200, done.StatusCode);
        Assert.Equal(closedAt, done["checkedInAt"].GetDateTime());
        Assert.Equal(closedAt, done["startedAt"].GetDateTime());

        var appointment = await LoadAsync(id);
        Assert.Equal(AppointmentStatus.Completed, appointment.Status);
        Assert.Equal(closedAt, appointment.CheckedInAt);
        Assert.Equal(closedAt, appointment.StartedAt);
        Assert.Equal(closedAt, appointment.CompletedAt);
    }

    [Fact]
    public async Task Completing_after_a_real_check_in_and_start_keeps_their_times()
    {
        Enable(FeatureKeys.LiveQueue);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var id = await World.BookAsync(patient, slot);
        OpenTheVisit(slot);

        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/check-in")).StatusCode);
        var checkedInAt = (await LoadAsync(id)).CheckedInAt;
        Factory.Clock.Advance(TimeSpan.FromMinutes(20));

        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/start")).StatusCode);
        var startedAt = (await LoadAsync(id)).StartedAt;
        Factory.Clock.Advance(TimeSpan.FromMinutes(15));
        var closedAt = Now;

        var done = await Staff.PostAsync($"{Dash(id)}/complete");

        Assert.Equal(200, done.StatusCode);
        var appointment = await LoadAsync(id);
        Assert.Equal(AppointmentStatus.Completed, appointment.Status);
        Assert.Equal(checkedInAt, appointment.CheckedInAt);
        Assert.Equal(startedAt, appointment.StartedAt);
        Assert.Equal(closedAt, appointment.CompletedAt);
        Assert.True(appointment.CheckedInAt < appointment.StartedAt);
    }

    // The queue's own sequence is untouched: a check-in still opens the visit and a start still puts the patient with
    // the doctor, and neither time is written by the other step.
    [Fact]
    public async Task The_normal_check_in_and_start_sequence_records_each_time_once()
    {
        Enable(FeatureKeys.LiveQueue);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var id = await World.BookAsync(patient, slot);
        OpenTheVisit(slot);
        var arrivedAt = Now;

        var checkedIn = await Staff.PostAsync($"{Dash(id)}/check-in");
        Assert.Equal(200, checkedIn.StatusCode);
        Assert.Equal("CheckedIn", checkedIn["status"].GetString());
        Assert.Equal(arrivedAt, checkedIn["checkedInAt"].GetDateTime());
        Assert.Equal(JsonValueKind.Null, checkedIn["startedAt"].ValueKind);

        Factory.Clock.Advance(TimeSpan.FromMinutes(10));
        var startedAt = Now;
        var started = await Staff.PostAsync($"{Dash(id)}/start");

        Assert.Equal(200, started.StatusCode);
        Assert.Equal("InProgress", started["status"].GetString());
        Assert.Equal(arrivedAt, started["checkedInAt"].GetDateTime());
        Assert.Equal(startedAt, started["startedAt"].GetDateTime());
    }
}
