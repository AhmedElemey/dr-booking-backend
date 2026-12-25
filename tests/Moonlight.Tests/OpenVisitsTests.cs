using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The desk has to be told about a visit nobody closed: one still checked in or in progress from an earlier day, and a
// confirmed one whose day passed without the patient ever arriving. The list only reads, and the line is the end of the
// day in Cairo time (Ahmed, Dec 22, 2026).
public class OpenVisitsTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private async Task<Guid> BookAsync(TimeSpan fromNow)
    {
        var patient = await World.NewPatientAsync();
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(fromNow)).Id });
        Assert.Equal(201, booked.StatusCode);
        return booked.Id;
    }

    private async Task<List<Guid>> ListedAsync()
    {
        var list = await ClinicAdmin.GetAsync("/api/v1/dashboard/visits/open");
        Assert.Equal(200, list.StatusCode);
        return list.Body.EnumerateArray().Select(row => row.GetProperty("id").GetGuid()).ToList();
    }

    private Task SetStatusAsync(Guid id, AppointmentStatus status, DateTime? checkedInAt = null) =>
        SetAsync(async d =>
        {
            var appointment = await d.Appointments.FirstAsync(a => a.Id == id);
            appointment.Status = status;
            appointment.CheckedInAt = checkedInAt;
            await d.SaveChangesAsync();
        });

    [Fact]
    public async Task A_visit_whose_day_passed_without_a_check_in_is_listed()
    {
        var id = await BookAsync(TimeSpan.FromDays(2));
        Assert.DoesNotContain(id, await ListedAsync());

        Factory.Clock.Advance(TimeSpan.FromDays(3));

        Assert.Contains(id, await ListedAsync());
    }

    [Fact]
    public async Task A_visit_still_open_from_an_earlier_day_is_listed()
    {
        var id = await BookAsync(TimeSpan.FromDays(2));
        await SetStatusAsync(id, AppointmentStatus.CheckedIn, Now);

        Factory.Clock.Advance(TimeSpan.FromDays(3));

        var row = (await ClinicAdmin.GetAsync("/api/v1/dashboard/visits/open")).Body.EnumerateArray()
            .Single(r => r.GetProperty("id").GetGuid() == id);
        Assert.Equal("CheckedIn", row.GetProperty("status").GetString());
        Assert.Equal(Doctor.Id, row.GetProperty("doctorId").GetGuid());
    }

    // D7: a visit belongs to an earlier day once its slot has ended, not once it has started. A slot that runs past
    // midnight is still today's visit at 00:10, and belongs to an earlier day from the next morning.
    [Fact]
    public async Task A_visit_whose_slot_runs_past_midnight_is_listed_only_after_its_slot_ends()
    {
        var patient = await World.NewPatientAsync();
        var slot = await World.NewSlotAsync(Doctor, TimeSpan.FromDays(1), minutes: 60);
        var id = await World.BookAsync(patient, slot);
        await SetStatusAsync(id, AppointmentStatus.CheckedIn, Now);

        // The same visit, on a slot that runs from 23:30 to 00:30 around the start of today.
        var startOfToday = ClinicTime.StartOfDayUtc(ClinicTime.LocalDate(Now, Cairo), Cairo);
        await SetAsync(async d =>
        {
            var row = await d.Slots.FirstAsync(x => x.Id == slot.Id);
            row.StartsAt = startOfToday.AddMinutes(-30);
            row.EndsAt = startOfToday.AddMinutes(30);
            await d.SaveChangesAsync();
        });

        Assert.DoesNotContain(id, await ListedAsync());

        Factory.Clock.Advance(TimeSpan.FromDays(1));

        Assert.Contains(id, await ListedAsync());
    }

    [Fact]
    public async Task A_visit_that_was_closed_is_not_listed()
    {
        var completed = await BookAsync(TimeSpan.FromDays(2));
        var cancelled = await BookAsync(TimeSpan.FromDays(3));
        await SetStatusAsync(completed, AppointmentStatus.Completed);
        await SetStatusAsync(cancelled, AppointmentStatus.Cancelled);

        Factory.Clock.Advance(TimeSpan.FromDays(4));

        var listed = await ListedAsync();
        Assert.DoesNotContain(completed, listed);
        Assert.DoesNotContain(cancelled, listed);
    }

    [Fact]
    public async Task A_doctor_does_not_get_the_desks_list()
    {
        await BookAsync(TimeSpan.FromDays(2));
        Factory.Clock.Advance(TimeSpan.FromDays(3));

        // Reception and the clinic admin only: a doctor's own day is the agenda, not this list.
        var refused = await DoctorSession.GetAsync("/api/v1/dashboard/visits/open");
        Assert.Equal(403, refused.StatusCode);
    }

    [Fact]
    public async Task A_visit_booked_for_a_family_member_names_the_member_and_the_relation()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var patient = await World.NewPatientAsync();
        var member = await NewMemberAsync(patient, "Omar");
        var booked = await patient.PostAsync("/api/v1/appointments",
            new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id, familyMemberId = member.Id });
        Assert.Equal(201, booked.StatusCode);

        Factory.Clock.Advance(TimeSpan.FromDays(3));

        // The desk reads the card by the person who is coming, not by the account that booked.
        var row = (await ClinicAdmin.GetAsync("/api/v1/dashboard/visits/open")).Body.EnumerateArray()
            .Single(r => r.GetProperty("id").GetGuid() == booked.Id);
        var family = row.GetProperty("familyMember");
        Assert.Equal("Omar", family.GetProperty("fullName").GetString());
        Assert.Equal("Child", family.GetProperty("relation").GetString());
        Assert.Equal(member.Id, family.GetProperty("id").GetGuid());

        // A visit booked for the account itself carries no member.
        var own = await BookAsync(TimeSpan.FromDays(5));
        Factory.Clock.Advance(TimeSpan.FromDays(6));
        var ownRow = (await ClinicAdmin.GetAsync("/api/v1/dashboard/visits/open")).Body.EnumerateArray()
            .Single(r => r.GetProperty("id").GetGuid() == own);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, ownRow.GetProperty("familyMember").ValueKind);
    }
}
