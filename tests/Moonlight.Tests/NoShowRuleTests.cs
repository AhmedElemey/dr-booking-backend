using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The clinic's no-show rule (Ahmed, Dec 21, 2026): the clinic sets how many no-shows inside a window put a patient on the
// red list, the desk sees that badge on the patient, and a clinic that asks for it has the account blocked by the rule
// itself. The count is never stored: it is read from the visits closed as a no-show inside the window, on the whole
// account, so a corrected no-show stops counting and a visit at another clinic never counted.
public class NoShowRuleTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Settings = "/api/v1/dashboard/settings/no-show";
    private const string Patients = "/api/v1/dashboard/patients";

    // The rule as the clinic admin saved it, written straight into the clinic row.
    private Task SetRuleAsync(int limit = 3, int windowMonths = 6, bool autoBlock = false) =>
        World.WithDbAsync(async d =>
        {
            var clinic = await d.Clinics.FirstAsync(c => c.Id == Clinic.Id);
            clinic.NoShowLimit = limit;
            clinic.NoShowWindowMonths = windowMonths;
            clinic.NoShowAutoBlock = autoBlock;
            await d.SaveChangesAsync();
            return true;
        });

    // A visit on a day that far back, in the state the test needs. Written into the database so the window can be tested
    // without moving the clock back months.
    private async Task<Guid> VisitAsync(Session patient, int daysAgo, AppointmentStatus status, Doctor? doctor = null)
    {
        var startsAt = Now.AddDays(-daysAgo);
        var slot = await World.NewSlotAtAsync(doctor ?? Doctor, startsAt, status: SlotStatus.Reserved);
        return await World.WithDbAsync(async d =>
        {
            var appointment = new Appointment
            {
                ClinicId = slot.ClinicId,
                SlotId = slot.Id,
                PatientUserId = patient.User!.Id,
                CreatedByUserId = patient.User.Id,
                Status = status,
                CreatedAt = startsAt.AddDays(-1),
                UpdatedAt = startsAt,
            };
            d.Appointments.Add(appointment);
            await d.SaveChangesAsync();
            return appointment.Id;
        });
    }

    // The desk closes a visit on a day that has already passed as a no-show, through the real endpoint, so the rule runs.
    // The day is a parameter because two visits of one doctor cannot sit on the same slot.
    private async Task<Guid> CloseAsNoShowAsync(Session patient, int daysAgo = 1)
    {
        var id = await VisitAsync(patient, daysAgo, AppointmentStatus.Confirmed);
        var closed = await Staff.PostAsync($"{Dash(id)}/no-show", new { reason = "Forgot" });
        Assert.Equal(200, closed.StatusCode);
        return id;
    }

    private static int? IntOrNull(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    private static bool? BoolOrNull(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private async Task<JsonElement> ListRowAsync(Guid patientUserId, Session? session = null)
    {
        var list = await (session ?? ClinicAdmin).GetAsync(Patients);
        Assert.Equal(200, list.StatusCode);
        foreach (var row in list.Body.EnumerateArray())
        {
            if (row.GetProperty("id").GetGuid() == patientUserId)
            {
                return row.Clone();
            }
        }

        throw new Xunit.Sdk.XunitException("The patient is not on the list.");
    }

    private async Task<PatientClinicBlock?> BlockAsync(Guid patientUserId) =>
        await World.WithDbAsync(d => d.PatientClinicBlocks.AsNoTracking()
            .FirstOrDefaultAsync(b => b.ClinicId == Clinic.Id && b.PatientUserId == patientUserId));

    private Task<List<ClinicAuditEntry>> AuditAsync(Guid patientUserId) =>
        World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Entity == "patientBlock" && a.EntityId == patientUserId)
            .ToListAsync());

    [Fact]
    public async Task Three_no_shows_inside_the_window_raise_the_red_alert_and_two_do_not()
    {
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);
        await VisitAsync(patient, 60, AppointmentStatus.NoShow);

        var two = await ListRowAsync(patient.User!.Id);
        Assert.Equal(2, IntOrNull(two, "noShowInWindow"));
        Assert.False(BoolOrNull(two, "noShowAlert"));

        await VisitAsync(patient, 10, AppointmentStatus.NoShow);

        var three = await ListRowAsync(patient.User!.Id);
        Assert.Equal(3, IntOrNull(three, "noShowInWindow"));
        Assert.True(BoolOrNull(three, "noShowAlert"));

        // The file carries the same two fields and the visits the count is made of.
        var file = await ClinicAdmin.GetAsync($"{Patients}/{patient.User!.Id}");
        Assert.Equal(200, file.StatusCode);
        Assert.Equal(3, IntOrNull(file.Body, "noShowInWindow"));
        Assert.True(BoolOrNull(file.Body, "noShowAlert"));
        var visits = file["noShowsInWindow"];
        Assert.Equal(3, visits.GetArrayLength());
        Assert.False(string.IsNullOrWhiteSpace(visits[0].GetProperty("doctorName").GetString()));
    }

    [Fact]
    public async Task A_no_show_older_than_the_window_and_a_corrected_one_do_not_count()
    {
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);
        await VisitAsync(patient, 60, AppointmentStatus.NoShow);
        // Older than the six-month window the clinic keeps.
        await VisitAsync(patient, 250, AppointmentStatus.NoShow);
        // A no-show the desk corrected back to a completed visit is no longer a no-show at all.
        await VisitAsync(patient, 20, AppointmentStatus.Completed);

        var row = await ListRowAsync(patient.User!.Id);
        Assert.Equal(2, IntOrNull(row, "noShowInWindow"));
        Assert.False(BoolOrNull(row, "noShowAlert"));
    }

    [Fact]
    public async Task Another_clinics_no_shows_do_not_count()
    {
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);

        var otherClinic = await World.NewClinicAsync("Other");
        var otherDoctor = await World.NewDoctorAsync(otherClinic);
        await VisitAsync(patient, 20, AppointmentStatus.NoShow, otherDoctor);
        await VisitAsync(patient, 25, AppointmentStatus.NoShow, otherDoctor);

        var row = await ListRowAsync(patient.User!.Id);
        Assert.Equal(1, IntOrNull(row, "noShowInWindow"));
        Assert.False(BoolOrNull(row, "noShowAlert"));
    }

    [Fact]
    public async Task The_automatic_block_writes_one_block_with_the_rule_reason_and_one_audit_row()
    {
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientBlock, FeatureKeys.PatientRecords);
        await SetRuleAsync(limit: 3, windowMonths: 6, autoBlock: true);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);
        await VisitAsync(patient, 60, AppointmentStatus.NoShow);

        // The third no-show reaches the limit, so the rule blocks the account as the visit is closed.
        await CloseAsNoShowAsync(patient);

        var block = await BlockAsync(patient.User!.Id);
        Assert.NotNull(block);
        Assert.True(block!.IsActive);
        Assert.Equal(PatientBlockSource.AutoNoShow, block.Source);
        Assert.Null(block.BlockedByUserId);
        Assert.Equal("غياب متكرر: 3 في آخر 6 شهور", block.Reason);

        var audit = Assert.Single(await AuditAsync(patient.User!.Id));
        Assert.Equal("autoCreated", audit.Action);
        Assert.Equal("غياب متكرر: 3 في آخر 6 شهور", audit.Reason);

        // And the desk is told the account is blocked, which is what the dashboard shows after the no-show.
        var state = await ClinicAdmin.GetAsync($"/api/v1/dashboard/patient-blocks/{patient.User!.Id}");
        Assert.Equal(200, state.StatusCode);
        Assert.True(state["blocked"].GetBoolean());
        Assert.Equal("AutoNoShow", state["source"].GetString());
    }

    [Fact]
    public async Task A_correction_into_a_no_show_feeds_the_rule_like_a_no_show_at_the_desk()
    {
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientBlock, FeatureKeys.PatientRecords);
        await SetRuleAsync(limit: 2, windowMonths: 6, autoBlock: true);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);

        // The desk closed the visit as completed, then corrected it to a no-show: that is the second one, and it has to
        // count and block exactly like a visit the desk closed as a no-show itself.
        var (id, _, _) = await CompletedVisitAsync(patient);
        var corrected = await ClinicAdmin.PostAsync($"{Dash(id)}/correct-status", new { toStatus = "NoShow", reason = "the patient never came" });
        Assert.Equal(200, corrected.StatusCode);

        var block = await BlockAsync(patient.User!.Id);
        Assert.NotNull(block);
        Assert.True(block!.IsActive);
        Assert.Equal(PatientBlockSource.AutoNoShow, block.Source);
        Assert.Equal("غياب متكرر: 2 في آخر 6 شهور", block.Reason);
        Assert.Single(await AuditAsync(patient.User!.Id));

        // And the patient file counts the corrected visit with the others.
        var file = await ClinicAdmin.GetAsync($"{Patients}/{patient.User!.Id}");
        Assert.Equal(200, file.StatusCode);
        Assert.Equal(2, IntOrNull(file.Body, "noShowInWindow"));
        Assert.True(BoolOrNull(file.Body, "noShowAlert"));
    }

    [Fact]
    public async Task The_rule_writes_no_second_block_while_the_block_is_active()
    {
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientBlock, FeatureKeys.PatientRecords);
        await SetRuleAsync(limit: 3, windowMonths: 6, autoBlock: true);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);
        await VisitAsync(patient, 60, AppointmentStatus.NoShow);
        await CloseAsNoShowAsync(patient);
        Assert.Single(await AuditAsync(patient.User!.Id));

        // One more no-show, closed at the desk after the block: the row and the log stay as they were.
        await CloseAsNoShowAsync(patient, daysAgo: 2);

        var block = await BlockAsync(patient.User!.Id);
        Assert.NotNull(block);
        Assert.True(block!.IsActive);
        Assert.Single(await AuditAsync(patient.User!.Id));
    }

    [Fact]
    public async Task With_the_patient_block_switch_off_the_rule_blocks_nothing()
    {
        // The rule needs the block switch too: a block written behind it would never be enforced on a booking.
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientRecords);
        await SetRuleAsync(limit: 3, windowMonths: 6, autoBlock: true);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);
        await VisitAsync(patient, 60, AppointmentStatus.NoShow);
        await CloseAsNoShowAsync(patient);

        Assert.Null(await BlockAsync(patient.User!.Id));
        Assert.Empty(await AuditAsync(patient.User!.Id));

        // The alert is still the desk's: the count reaches the limit even though nothing was blocked.
        var row = await ListRowAsync(patient.User!.Id);
        Assert.True(BoolOrNull(row, "noShowAlert"));
    }

    [Fact]
    public async Task With_the_automatic_block_off_the_alert_still_shows_and_nothing_is_blocked()
    {
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientBlock, FeatureKeys.PatientRecords);
        await SetRuleAsync(limit: 3, windowMonths: 6, autoBlock: false);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);
        await VisitAsync(patient, 60, AppointmentStatus.NoShow);
        await CloseAsNoShowAsync(patient);

        var row = await ListRowAsync(patient.User!.Id);
        Assert.Equal(3, IntOrNull(row, "noShowInWindow"));
        Assert.True(BoolOrNull(row, "noShowAlert"));
        Assert.Null(await BlockAsync(patient.User!.Id));
    }

    [Fact]
    public async Task With_the_switch_off_no_alert_is_sent_and_the_settings_are_feature_disabled()
    {
        // The list itself belongs to patientRecords; the no-show rule is the switch under test here.
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);
        await VisitAsync(patient, 60, AppointmentStatus.NoShow);
        await VisitAsync(patient, 90, AppointmentStatus.NoShow);

        var row = await ListRowAsync(patient.User!.Id);
        Assert.Null(IntOrNull(row, "noShowInWindow"));
        Assert.Null(BoolOrNull(row, "noShowAlert"));

        var file = await ClinicAdmin.GetAsync($"{Patients}/{patient.User!.Id}");
        Assert.Equal(200, file.StatusCode);
        Assert.Null(IntOrNull(file.Body, "noShowInWindow"));

        foreach (var response in new[]
        {
            await ClinicAdmin.GetAsync(Settings),
            await ClinicAdmin.PutAsync(Settings, new { limit = 3, windowMonths = 6, autoBlock = true }),
        })
        {
            Assert.Equal(403, response.StatusCode);
            Assert.Equal("FEATURE_DISABLED", response.Code);
        }
    }

    [Fact]
    public async Task Reception_sees_the_alert_and_is_refused_the_settings()
    {
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);
        await VisitAsync(patient, 60, AppointmentStatus.NoShow);
        await VisitAsync(patient, 90, AppointmentStatus.NoShow);

        var row = await ListRowAsync(patient.User!.Id, Staff);
        Assert.Equal(3, IntOrNull(row, "noShowInWindow"));
        Assert.True(BoolOrNull(row, "noShowAlert"));

        Assert.Equal(403, (await Staff.GetAsync(Settings)).StatusCode);
        Assert.Equal(403, (await Staff.PutAsync(Settings, new { limit = 5, windowMonths = 3, autoBlock = true })).StatusCode);

        // A doctor reads the list too, and the alert is the clinic's, not his own visits'.
        var doctorRow = await ListRowAsync(patient.User!.Id, DoctorSession);
        Assert.Equal(3, IntOrNull(doctorRow, "noShowInWindow"));
    }

    [Fact]
    public async Task The_rule_is_validated_and_every_change_is_audited()
    {
        Enable(FeatureKeys.NoShowRule, FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await VisitAsync(patient, 30, AppointmentStatus.NoShow);
        await VisitAsync(patient, 40, AppointmentStatus.NoShow);
        await VisitAsync(patient, 50, AppointmentStatus.NoShow);

        // The rule's own bounds: a limit of 1 to 20 and a window of 1 to 24 months.
        Assert.Equal(400, (await ClinicAdmin.PutAsync(Settings, new { limit = 0, windowMonths = 6, autoBlock = false })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PutAsync(Settings, new { limit = 21, windowMonths = 6, autoBlock = false })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PutAsync(Settings, new { limit = 3, windowMonths = 0, autoBlock = false })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PutAsync(Settings, new { limit = 3, windowMonths = 25, autoBlock = false })).StatusCode);

        var saved = await ClinicAdmin.PutAsync(Settings, new { limit = 3, windowMonths = 6, autoBlock = true });
        Assert.Equal(200, saved.StatusCode);
        Assert.Equal(3, saved["limit"].GetInt32());
        Assert.Equal(6, saved["windowMonths"].GetInt32());
        Assert.True(saved["autoBlock"].GetBoolean());
        // Three no-shows inside the window and a limit of three: this clinic has one patient over it right now.
        Assert.Equal(1, saved["patientsOverLimit"].GetInt32());

        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Entity == "clinic" && a.Action == "noShowPolicy.changed")
            .ToListAsync());
        var row = Assert.Single(audit);
        Assert.Contains("\"limit\": 3", row.AfterJson);
        Assert.Contains("\"autoBlock\": true", row.AfterJson);

        // Reading it back answers the rule that is in force.
        var read = await ClinicAdmin.GetAsync(Settings);
        Assert.Equal(200, read.StatusCode);
        Assert.True(read["autoBlock"].GetBoolean());
        Assert.Equal(1, read["patientsOverLimit"].GetInt32());
    }
}
