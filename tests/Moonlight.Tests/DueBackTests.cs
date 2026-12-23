using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// F4.3: the patients due back. A visit whose doctor set a follow-up in the next 30 days or the last 30 is listed until
// the patient has a booking on or after that date, and only for the clinic that owns the visit.
public class DueBackTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private async Task<Guid> BookAsync(TimeSpan fromNow, Session? patient = null)
    {
        patient ??= await World.NewPatientAsync();
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(fromNow)).Id });
        Assert.Equal(201, booked.StatusCode);
        return booked.Id;
    }

    /// <summary>Books a slot and then moves it into the past, which the patient's own booking call would refuse.</summary>
    private async Task<Guid> BookInThePastAsync(TimeSpan fromNow, Session patient)
    {
        var slot = await SlotAsync(TimeSpan.FromDays(5));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id });
        Assert.Equal(201, booked.StatusCode);
        await SetAsync(async d =>
        {
            var row = await d.Slots.FirstAsync(x => x.Id == slot.Id);
            row.StartsAt = Now.Add(fromNow);
            row.EndsAt = Now.Add(fromNow).AddMinutes(30);
            await d.SaveChangesAsync();
        });
        return booked.Id;
    }

    /// <summary>Closes a visit with a follow-up that falls <paramref name="daysFromToday"/> clinic-local days from today.</summary>
    private Task SetFollowUpAsync(Guid id, int daysFromToday) => SetAsync(async d =>
    {
        var appointment = await d.Appointments.Include(a => a.Slot).FirstAsync(a => a.Id == id);
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
        var due = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(Now, zone)).AddDays(daysFromToday);
        appointment.Status = AppointmentStatus.Completed;
        appointment.FollowUpDays = daysFromToday;
        appointment.FollowUpOn = due;
        await d.SaveChangesAsync();
    });

    private DateOnly LocalToday() => ClinicTime.LocalDate(Now, Cairo);

    private async Task<List<(Guid Id, DateOnly DueBackOn, int Days)>> ListedAsync(Session? session = null)
    {
        var list = await (session ?? ClinicAdmin).GetAsync("/api/v1/dashboard/visits/due-back");
        Assert.Equal(200, list.StatusCode);
        return list.Body.EnumerateArray()
            .Select(row => (
                row.GetProperty("id").GetGuid(),
                DateOnly.Parse(row.GetProperty("dueBackOn").GetString()!),
                row.GetProperty("daysFromToday").GetInt32()))
            .ToList();
    }

    [Fact]
    public async Task A_visit_due_back_is_listed_with_its_date_and_how_far_it_is()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var id = await BookAsync(TimeSpan.FromDays(-2));
        await SetFollowUpAsync(id, -1);

        var row = Assert.Single(await ListedAsync());
        Assert.Equal(id, row.Id);
        Assert.Equal(-1, row.Days);
        Assert.Equal(-1, row.DueBackOn.DayNumber - LocalToday().DayNumber);
    }

    [Fact]
    public async Task The_window_takes_thirty_days_either_side_and_nothing_past_them()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var insideFuture = await BookAsync(TimeSpan.FromDays(-1));
        var insidePast = await BookAsync(TimeSpan.FromDays(-2));
        var outsideFuture = await BookAsync(TimeSpan.FromDays(-3));
        var outsidePast = await BookAsync(TimeSpan.FromDays(-4));
        await SetFollowUpAsync(insideFuture, 30);
        await SetFollowUpAsync(insidePast, -30);
        await SetFollowUpAsync(outsideFuture, 31);
        await SetFollowUpAsync(outsidePast, -31);

        var listed = await ListedAsync();
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, r => r.Id == insideFuture);
        Assert.Contains(listed, r => r.Id == insidePast);
        Assert.DoesNotContain(listed, r => r.Id == outsideFuture);
        Assert.DoesNotContain(listed, r => r.Id == outsidePast);
        // Overdue first: the desk works the ones already late, then the ones still to come.
        Assert.Equal(insidePast, listed[0].Id);
    }

    [Fact]
    public async Task A_cancelled_visit_never_appears()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var id = await BookAsync(TimeSpan.FromDays(-2));
        await SetFollowUpAsync(id, -3);
        Assert.Single(await ListedAsync());

        await SetAsync(async d =>
        {
            var appointment = await d.Appointments.FirstAsync(a => a.Id == id);
            appointment.Status = AppointmentStatus.Cancelled;
            await d.SaveChangesAsync();
        });

        Assert.Empty(await ListedAsync());
    }

    [Fact]
    public async Task The_list_is_behind_the_follow_up_switch()
    {
        Disable(FeatureKeys.FollowUpVisits);

        var list = await ClinicAdmin.GetAsync("/api/v1/dashboard/visits/due-back");

        Assert.Equal(403, list.StatusCode);
        Assert.Equal("FEATURE_DISABLED", list.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_patient_who_has_already_booked_for_the_due_date_is_not_due_back()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var patient = await World.NewPatientAsync();
        var visit = await BookAsync(TimeSpan.FromDays(-2), patient);
        await SetFollowUpAsync(visit, -7);
        Assert.Single(await ListedAsync());

        // A booking on or after the due date is the booking the desk would have made.
        await BookAsync(TimeSpan.FromDays(3), patient);

        Assert.Empty(await ListedAsync());
    }

    [Fact]
    public async Task A_booking_before_the_due_date_does_not_take_the_row_away()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var patient = await World.NewPatientAsync();
        var visit = await BookAsync(TimeSpan.FromDays(-2), patient);
        await SetFollowUpAsync(visit, -1);
        // The patient was in yesterday, before the due date: that does not answer today's follow-up.
        await BookInThePastAsync(TimeSpan.FromDays(-1), patient);

        Assert.Single(await ListedAsync());
    }

    [Fact]
    public async Task Another_clinics_visit_is_not_listed()
    {
        Enable(FeatureKeys.FollowUpVisits);
        var id = await BookAsync(TimeSpan.FromDays(-2));
        await SetFollowUpAsync(id, -10);

        var other = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync()));
        var list = await other.GetAsync("/api/v1/dashboard/visits/due-back");

        Assert.Equal(200, list.StatusCode);
        Assert.Empty(list.Body.EnumerateArray());
    }

    [Fact]
    public async Task A_plain_doctor_may_not_ask()
    {
        Enable(FeatureKeys.FollowUpVisits);
        Assert.Equal(403, (await DoctorSession.GetAsync("/api/v1/dashboard/visits/due-back")).StatusCode);
    }
}
