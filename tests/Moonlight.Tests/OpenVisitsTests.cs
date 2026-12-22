using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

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
}
