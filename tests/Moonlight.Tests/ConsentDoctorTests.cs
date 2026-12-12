using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A consent belongs to the doctor who will carry out the appointment, not to whoever has the page open. Staff writing
// it store doctor A; the doctor writing their own stores themselves; another doctor cannot reach the appointment at all.
public class ConsentDoctorTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static object Consent(Guid appointmentId) => new
    {
        kind = "Consent",
        title = "Consent for treatment",
        appointmentId,
        visibleToPatient = true,
    };

    private Task<Guid?> StoredDoctorAsync(Guid appointmentId, RecordKind kind) =>
        World.WithDbAsync(d => d.PatientRecordEntries
            .Where(e => e.AppointmentId == appointmentId && e.Kind == kind)
            .Select(e => e.DoctorId)
            .FirstOrDefaultAsync());

    // Ahmed, Dec 13, 2026: writing a patient record entry is the doctor's work. Reception used to be able to file a
    // signed consent; it is now refused, and nothing is stored.
    [Fact]
    public async Task Reception_cannot_write_a_consent()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        var appointmentId = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));

        var response = await Staff.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/records", Consent(appointmentId));

        Assert.Equal(403, response.StatusCode);
        Assert.Null(await StoredDoctorAsync(appointmentId, RecordKind.Consent));
    }

    [Fact]
    public async Task The_doctor_writing_their_own_consent_stores_themselves()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        var appointmentId = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));

        var response = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/records", Consent(appointmentId));

        Assert.Equal(201, response.StatusCode);
        Assert.Equal(Doctor.Id, await StoredDoctorAsync(appointmentId, RecordKind.Consent));
    }

    [Fact]
    public async Task Another_doctor_cannot_write_a_consent_on_the_appointment()
    {
        Enable(FeatureKeys.PatientRecords);
        var other = await World.NewDoctorAsync(Clinic, "Dr Other");
        var otherSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(other.UserId).AsTask()))!);
        var patient = await World.NewPatientAsync();
        var appointmentId = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));

        var response = await otherSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/records", Consent(appointmentId));

        // A doctor's dashboard scope is their own appointments, so the patient is not found and nothing is stored.
        Assert.Equal(404, response.StatusCode);
        Assert.Null(await StoredDoctorAsync(appointmentId, RecordKind.Consent));
    }

    [Fact]
    public async Task A_note_still_belongs_to_the_doctor_who_wrote_it()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        var appointmentId = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));

        var response = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{patient.User!.Id}/records",
            new { kind = "Note", title = "Seen", appointmentId, visibleToPatient = false });

        Assert.Equal(201, response.StatusCode);
        Assert.Equal(Doctor.Id, await StoredDoctorAsync(appointmentId, RecordKind.Note));
    }
}
