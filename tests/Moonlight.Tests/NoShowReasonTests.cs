using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A no-show carries the desk's reason: the picklist answer and its own words. The answer is stored by name so the
// reports can group by it, and the visit keeps it for the patient file.
public class NoShowReasonTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Guid Id, Session Patient)> VisitAsync()
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var id = await World.BookAsync(patient, slot);
        // The clock rule lets a visit close out once its slot has started.
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        return (id, patient);
    }

    private Task<Appointment> StoredAsync(Guid id) =>
        World.WithDbAsync(d => d.Appointments.AsNoTracking().SingleAsync(a => a.Id == id));

    [Fact]
    public async Task The_desks_reason_is_kept_on_the_visit_and_returned()
    {
        var (id, _) = await VisitAsync();

        var response = await Staff.PostAsync($"{Dash(id)}/no-show", new { reason = "Transport", note = "المواصلات اتأخرت" });

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("NoShow", response["status"].GetString());
        Assert.Equal("Transport", response["noShowReason"].GetString());
        Assert.Equal("المواصلات اتأخرت", response["noShowNote"].GetString());
        var appointment = await StoredAsync(id);
        Assert.Equal(NoShowReason.Transport, appointment.NoShowReason);
        Assert.Equal("المواصلات اتأخرت", appointment.NoShowNote);
    }

    [Fact]
    public async Task A_reason_the_platform_does_not_know_is_refused_and_the_visit_stays_open()
    {
        var (id, _) = await VisitAsync();

        var response = await Staff.PostAsync($"{Dash(id)}/no-show", new { reason = "Because I said so" });

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("VALIDATION_FAILED", response.Code);
        var appointment = await StoredAsync(id);
        Assert.NotEqual(AppointmentStatus.NoShow, appointment.Status);
        Assert.Null(appointment.NoShowReason);
    }

    [Fact]
    public async Task A_note_longer_than_the_limit_is_refused()
    {
        var (id, _) = await VisitAsync();

        var response = await Staff.PostAsync($"{Dash(id)}/no-show", new { reason = "Other", note = new string('x', 501) });

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("VALIDATION_FAILED", response.Code);
        Assert.NotEqual(AppointmentStatus.NoShow, (await StoredAsync(id)).Status);
    }

    // An older client sends nothing and still closes the visit: the reason is an addition, not a new requirement.
    [Fact]
    public async Task A_no_show_with_no_reason_still_closes_the_visit()
    {
        var (id, _) = await VisitAsync();

        var response = await Staff.PostAsync($"{Dash(id)}/no-show");

        Assert.Equal(200, response.StatusCode);
        var appointment = await StoredAsync(id);
        Assert.Equal(AppointmentStatus.NoShow, appointment.Status);
        Assert.Null(appointment.NoShowReason);
        Assert.Null(appointment.NoShowNote);
    }

    [Fact]
    public async Task The_patients_file_shows_the_reason_of_the_visit()
    {
        Enable(FeatureKeys.PatientRecords);
        var (id, patient) = await VisitAsync();
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/no-show", new { reason = "Forgot" })).StatusCode);

        var file = await Staff.GetAsync($"/api/v1/dashboard/patients/{patient.User!.Id}");

        Assert.Equal(200, file.StatusCode);
        var visit = file["appointments"].EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == id);
        Assert.Equal("Forgot", visit.GetProperty("noShowReason").GetString());
        Assert.Null(visit.GetProperty("noShowNote").GetString());
    }

    // Closing a visit as Completed leaves the two columns alone, so a corrected no-show keeps the reason it was
    // closed with and a completed visit never grows one.
    [Fact]
    public async Task A_completed_visit_carries_no_reason()
    {
        var (id, _) = await VisitAsync();

        var response = await Staff.PostAsync($"{Dash(id)}/complete");

        Assert.Equal(200, response.StatusCode);
        var appointment = await StoredAsync(id);
        Assert.Equal(AppointmentStatus.Completed, appointment.Status);
        Assert.Null(appointment.NoShowReason);
    }
}
