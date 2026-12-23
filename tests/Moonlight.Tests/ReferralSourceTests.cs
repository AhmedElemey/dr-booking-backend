using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// F10: «كيف عرفت بنا» at booking. The answer is optional, it is stored as one of a fixed set of codes, and it exists for
// the report only - no patient payload and no clinic payload carries it back.
public class ReferralSourceTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<Session> PatientAsync()
    {
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        return patient;
    }

    [Fact]
    public async Task Booking_without_an_answer_stores_null()
    {
        Enable(FeatureKeys.ReferralSource);
        var patient = await PatientAsync();
        var slot = await SlotAsync(TimeSpan.FromDays(2));

        var response = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id });

        Assert.Equal(201, response.StatusCode);
        var id = response.Id;
        Assert.Null(await World.WithDbAsync(db => db.Appointments.Where(a => a.Id == id).Select(a => a.ReferralSource).FirstAsync()));
    }

    [Fact]
    public async Task An_answer_is_stored_as_its_code()
    {
        Enable(FeatureKeys.ReferralSource);
        var patient = await PatientAsync();
        var slot = await SlotAsync(TimeSpan.FromDays(2));

        var response = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, referralSource = "Instagram" });

        Assert.Equal(201, response.StatusCode);
        Assert.Equal("instagram", await World.WithDbAsync(db => db.Appointments.Where(a => a.Id == response.Id).Select(a => a.ReferralSource).FirstAsync()));
    }

    [Fact]
    public async Task An_unknown_code_is_refused()
    {
        Enable(FeatureKeys.ReferralSource);
        var patient = await PatientAsync();
        var slot = await SlotAsync(TimeSpan.FromDays(2));

        var response = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, referralSource = "a billboard" });

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("VALIDATION_FAILED", response.Code);
    }

    // The answer is for the report only: neither the patient's own appointment nor the clinic's copy may carry it.
    [Fact]
    public async Task The_answer_is_in_no_appointment_payload()
    {
        Enable(FeatureKeys.ReferralSource);
        var patient = await PatientAsync();
        var slot = await SlotAsync(TimeSpan.FromDays(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, referralSource = "friend" });
        Assert.Equal(201, booked.StatusCode);

        var patientView = await patient.GetAsync($"/api/v1/appointments/{booked.Id}");
        var clinicView = await Staff.GetAsync(Dash(booked.Id));

        Assert.Equal(200, patientView.StatusCode);
        Assert.Equal(200, clinicView.StatusCode);
        Assert.False(patientView.Body.TryGetProperty("referralSource", out _));
        Assert.False(clinicView.Body.TryGetProperty("referralSource", out _));
    }

    // The question is optional and must never block a booking: while the switch is off the answer is dropped, not
    // refused, so a patient whose picker was open when an admin turned the switch off still gets the appointment.
    [Fact]
    public async Task An_answer_while_the_switch_is_off_is_dropped_and_the_booking_stands()
    {
        Disable(FeatureKeys.ReferralSource);
        var patient = await PatientAsync();
        var slot = await SlotAsync(TimeSpan.FromDays(2));

        var response = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, referralSource = "google" });

        Assert.Equal(201, response.StatusCode);
        Assert.Null(await World.WithDbAsync(db => db.Appointments.Where(a => a.Id == response.Id).Select(a => a.ReferralSource).FirstAsync()));
    }

    // A code that is not one of the eight is a client bug, so it stays a 400 whichever way the switch is set.
    [Fact]
    public async Task An_unknown_code_is_refused_while_the_switch_is_off_too()
    {
        Disable(FeatureKeys.ReferralSource);
        var patient = await PatientAsync();
        var slot = await SlotAsync(TimeSpan.FromDays(2));

        var response = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, referralSource = "a billboard" });

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("VALIDATION_FAILED", response.Code);
    }
}
