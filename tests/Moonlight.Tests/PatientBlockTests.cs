using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Patient blocking (Ahmed, Dec 21, 2026): the clinic admin stops one account from booking at that clinic, with a reason
// that is recorded, and lifts it the same way. A block never touches the patient's file, their past visits or their money,
// and the patient is never told they were blocked: every refusal they see is the one generic code.
public class PatientBlockTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Blocks = "/api/v1/dashboard/patient-blocks";

    private Task<Resp> BlockAsync(Session admin, Guid patientUserId, string? reason = "إساءة للموظفين") =>
        admin.PostAsync($"{Blocks}/{patientUserId}", new { reason });

    [Fact]
    public async Task A_block_stops_new_bookings_and_the_patient_gets_one_generic_refusal()
    {
        Enable(FeatureKeys.PatientBlock);
        var patient = await World.NewPatientAsync();
        var kept = await World.BookAsync(patient, await LocalSlotAsync(2, 9));

        var blocked = await BlockAsync(ClinicAdmin, patient.User!.Id);
        Assert.Equal(201, blocked.StatusCode);
        Assert.Equal("إساءة للموظفين", blocked["reason"].GetString());

        // A new booking at this clinic is refused with the one generic code, and the slot is left open for someone else.
        var slot = await LocalSlotAsync(4, 9);
        var refused = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id });
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("BOOKING_UNAVAILABLE", refused.Code);
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(slot.Id));

        // The booking that was already made stays: the clinic decides whether to cancel it.
        Assert.Equal(AppointmentStatus.Confirmed, (await AppointmentAsync(kept)).Status);
    }

    [Fact]
    public async Task The_desk_cannot_book_a_blocked_patient_and_is_told_why()
    {
        Enable(FeatureKeys.PatientBlock);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);

        var slot = await LocalSlotAsync(5, 10);
        var refused = await Staff.PostAsync("/api/v1/dashboard/appointments", new { slotId = slot.Id, patientPhone = patient.User!.Phone, patientName = "مريض" });
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("PATIENT_BLOCKED_AT_CLINIC", refused.Code);
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(slot.Id));
    }

    [Fact]
    public async Task The_block_covers_the_whole_account_family_members_included()
    {
        Enable(FeatureKeys.PatientBlock, FeatureKeys.FamilyAccounts);
        var patient = await World.NewPatientAsync();
        var member = await NewMemberAsync(patient);
        await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);

        var refused = await patient.PostAsync("/api/v1/appointments", new { slotId = (await LocalSlotAsync(6, 9)).Id, familyMemberId = member.Id });
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("BOOKING_UNAVAILABLE", refused.Code);
    }

    [Fact]
    public async Task Only_the_clinic_admin_blocks_and_the_reason_is_required()
    {
        Enable(FeatureKeys.PatientBlock);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await LocalSlotAsync(2, 11));

        Assert.Equal(403, (await BlockAsync(Staff, patient.User!.Id)).StatusCode);
        Assert.Equal(400, (await BlockAsync(ClinicAdmin, patient.User!.Id, "   ")).StatusCode);
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);
        var again = await BlockAsync(ClinicAdmin, patient.User!.Id);
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("PATIENT_ALREADY_BLOCKED", again.Code);

        // The block and its reason are in the clinic's audit log.
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Entity == "patientBlock" && a.EntityId == patient.User!.Id)
            .ToListAsync());
        Assert.Single(audit);
        Assert.Equal("patient.blocked", audit[0].Action);
        Assert.Equal("إساءة للموظفين", audit[0].Reason);
    }

    [Fact]
    public async Task Rescheduling_is_refused_too_and_the_waiting_list_refuses()
    {
        Enable(FeatureKeys.PatientBlock, FeatureKeys.WaitingList, FeatureKeys.PatientSelfService);
        var patient = await World.NewPatientAsync();
        var kept = await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        var keptSlotId = (await AppointmentAsync(kept)).SlotId;
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);

        // The block covers the visit the account already has, not only the next one: the desk's reschedule is refused
        // with the code that tells reception the account is blocked (Ahmed, Dec 21, 2026).
        var deskMove = await ClinicAdmin.PostAsync($"{Dash(kept)}/reschedule", new { slotId = (await LocalSlotAsync(3, 9)).Id });
        Assert.Equal(409, deskMove.StatusCode);
        Assert.Equal("PATIENT_BLOCKED_AT_CLINIC", deskMove.Code);

        // The patient's own reschedule gets the booking's generic code, which says nothing about a block.
        var patientMove = await patient.PostAsync($"{Patient(kept)}/reschedule", new { slotId = (await LocalSlotAsync(4, 9)).Id });
        Assert.Equal(403, patientMove.StatusCode);
        Assert.Equal("BOOKING_UNAVAILABLE", patientMove.Code);

        // The booking itself is left where it was: cancelling it is the clinic's call.
        var unchanged = await AppointmentAsync(kept);
        Assert.Equal(AppointmentStatus.Confirmed, unchanged.Status);
        Assert.Equal(keptSlotId, unchanged.SlotId);

        // Waiting for a slot at the clinic that blocked the account is refused with the same generic code.
        var joined = await patient.PostAsync("/api/v1/waiting-list", new { doctorId = Doctor.Id, date = Today(Now).AddDays(10).ToString("yyyy-MM-dd") });
        Assert.Equal(403, joined.StatusCode);
        Assert.Equal("BOOKING_UNAVAILABLE", joined.Code);
    }

    [Fact]
    public async Task Cancelling_the_upcoming_bookings_cancels_them_the_normal_way()
    {
        Enable(FeatureKeys.PatientBlock);
        var patient = await World.NewPatientAsync();
        var first = await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        var second = await World.BookAsync(patient, await LocalSlotAsync(4, 9));
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);

        var cancelled = await ClinicAdmin.PostAsync($"{Blocks}/{patient.User!.Id}/cancel-upcoming", new { reason = "حظر" });
        Assert.Equal(200, cancelled.StatusCode);
        Assert.Equal(2, cancelled["cancelled"].GetInt32());

        foreach (var id in new[] { first, second })
        {
            var appointment = await AppointmentAsync(id);
            Assert.Equal(AppointmentStatus.Cancelled, appointment.Status);
            Assert.Equal(CancelledBy.Clinic, appointment.CancelledBy);
        }

        // Nothing is left to cancel, and the block is still in place.
        Assert.Equal(0, (await ClinicAdmin.PostAsync($"{Blocks}/{patient.User!.Id}/cancel-upcoming", new { }))["cancelled"].GetInt32());
        Assert.True((await ClinicAdmin.GetAsync($"{Blocks}/{patient.User!.Id}"))["blocked"].GetBoolean());
    }

    [Fact]
    public async Task With_the_switch_off_every_block_endpoint_is_feature_disabled()
    {
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        var id = patient.User!.Id;

        foreach (var response in new[]
        {
            await ClinicAdmin.GetAsync(Blocks),
            await ClinicAdmin.GetAsync($"{Blocks}/{id}"),
            await ClinicAdmin.PostAsync($"{Blocks}/{id}", new { reason = "x" }),
            await ClinicAdmin.PostAsync($"{Blocks}/{id}/unblock", new { }),
            await ClinicAdmin.PostAsync($"{Blocks}/{id}/cancel-upcoming", new { }),
        })
        {
            Assert.Equal(403, response.StatusCode);
            Assert.Equal("FEATURE_DISABLED", response.Code);
        }

        // Nothing was written for this clinic while the switch was off (the database is shared with the other tests).
        var rows = await World.WithDbAsync(d => d.PatientClinicBlocks.AsNoTracking().CountAsync(b => b.ClinicId == Clinic.Id));
        Assert.Equal(0, rows);
    }

    [Fact]
    public async Task Another_clinics_admin_cannot_see_or_lift_the_block()
    {
        Enable(FeatureKeys.PatientBlock);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);

        var otherClinic = await World.NewClinicAsync("Other");
        var otherDoctor = await World.NewDoctorAsync(otherClinic);
        await World.NewSlotAsync(otherDoctor, TimeSpan.FromDays(2));
        var otherAdmin = await World.LoginAsync(await World.NewStaffAsync(otherClinic, isAdmin: true));

        var list = await otherAdmin.GetAsync(Blocks);
        Assert.Equal(200, list.StatusCode);
        Assert.Equal(0, list.Body.GetArrayLength());

        Assert.Equal(404, (await otherAdmin.GetAsync($"{Blocks}/{patient.User!.Id}")).StatusCode);
        Assert.Equal(404, (await otherAdmin.PostAsync($"{Blocks}/{patient.User!.Id}/unblock", new { })).StatusCode);
        Assert.Equal(404, (await otherAdmin.PostAsync($"{Blocks}/{patient.User!.Id}/cancel-upcoming", new { })).StatusCode);

        // The block is still the first clinic's.
        Assert.True((await ClinicAdmin.GetAsync($"{Blocks}/{patient.User!.Id}"))["blocked"].GetBoolean());
    }

    [Fact]
    public async Task A_block_at_one_clinic_does_not_follow_the_account_to_another()
    {
        Enable(FeatureKeys.PatientBlock);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);

        var otherClinic = await World.NewClinicAsync("Other");
        var otherDoctor = await World.NewDoctorAsync(otherClinic);
        var otherAdmin = await World.LoginAsync(await World.NewStaffAsync(otherClinic, isAdmin: true));

        // Before this patient is one of its own, the other clinic can neither see nor touch a block it never made.
        Assert.Equal(404, (await otherAdmin.GetAsync($"{Blocks}/{patient.User!.Id}")).StatusCode);
        Assert.Equal(404, (await otherAdmin.PostAsync($"{Blocks}/{patient.User!.Id}", new { reason = "x" })).StatusCode);
        Assert.Equal(404, (await otherAdmin.PostAsync($"{Blocks}/{patient.User!.Id}/unblock", new { })).StatusCode);

        // The block belongs to the first clinic: the same account books the other clinic's slot normally.
        var otherSlot = await World.NewSlotAsync(otherDoctor, TimeSpan.FromDays(3));
        Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments", new { slotId = otherSlot.Id })).StatusCode);

        // And the clinic that has now seen the patient reads no block of its own for them.
        var seen = await otherAdmin.GetAsync($"{Blocks}/{patient.User!.Id}");
        Assert.Equal(200, seen.StatusCode);
        Assert.False(seen["blocked"].GetBoolean());
    }

    [Fact]
    public async Task A_blocked_account_is_not_told_about_a_freed_slot()
    {
        Enable(FeatureKeys.PatientBlock, FeatureKeys.WaitingList);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        var day = Today(Now).AddDays(10);
        Assert.Equal(201, (await patient.PostAsync("/api/v1/waiting-list", new { doctorId = Doctor.Id, date = day.ToString("yyyy-MM-dd") })).StatusCode);
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);

        // Someone else books a slot on that day and the desk cancels it, which is what tells the waiting list a slot opened.
        var other = await World.NewPatientAsync();
        var otherAppointment = await World.BookAsync(other, await LocalSlotAsync(10, 9));
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Dash(otherAppointment)}/cancel")).StatusCode);

        // The blocked patient is still Waiting: nothing was sent to them about a booking they cannot make.
        var status = await World.WithDbAsync(d => d.WaitingListEntries.AsNoTracking()
            .Where(w => w.PatientUserId == patient.User!.Id)
            .Select(w => w.Status).FirstAsync());
        Assert.Equal(WaitingListStatus.Waiting, status);
    }

    [Fact]
    public async Task Reception_sees_the_badge_but_not_the_reason()
    {
        Enable(FeatureKeys.PatientBlock);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);

        var seen = await Staff.GetAsync($"{Blocks}/{patient.User!.Id}");
        Assert.Equal(200, seen.StatusCode);
        Assert.True(seen["blocked"].GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, seen.Body.GetProperty("reason").ValueKind);
    }

    [Fact]
    public async Task The_agenda_and_the_patient_list_mark_a_blocked_patient()
    {
        // patientRecords gates the patient list itself: with it off the list answers FEATURE_DISABLED to everyone, and the
        // badge would never be reachable there.
        Enable(FeatureKeys.PatientBlock, FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        var kept = await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);
        var keptId = (await AppointmentAsync(kept)).Id;

        // The agenda's row of the booking that was already made says the patient is blocked, and nothing else about it:
        // the reason is the admin's to read.
        var from = DateOnly.FromDateTime(DateTime.UtcNow);
        var agenda = await Staff.GetAsync($"/api/v1/dashboard/appointments?from={from:yyyy-MM-dd}&to={from.AddDays(7):yyyy-MM-dd}");
        Assert.Equal(200, agenda.StatusCode);
        var row = agenda["items"].EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == keptId);
        Assert.True(row.GetProperty("blocked").GetBoolean());
        Assert.DoesNotContain("reason", row.EnumerateObject().Select(f => f.Name));

        // The desk's patient list marks the same account.
        var list = await Staff.GetAsync("/api/v1/dashboard/patients");
        Assert.Equal(200, list.StatusCode);
        var listed = list.Body.EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == patient.User!.Id);
        Assert.True(listed.GetProperty("blocked").GetBoolean());
    }

    [Fact]
    public async Task Lifting_the_block_lets_the_patient_book_again()
    {
        Enable(FeatureKeys.PatientBlock);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await LocalSlotAsync(2, 9));
        Assert.Equal(201, (await BlockAsync(ClinicAdmin, patient.User!.Id)).StatusCode);

        var state = await ClinicAdmin.GetAsync($"{Blocks}/{patient.User!.Id}");
        Assert.True(state["blocked"].GetBoolean());
        Assert.Equal("إساءة للموظفين", state["reason"].GetString());

        var lifted = await ClinicAdmin.PostAsync($"{Blocks}/{patient.User!.Id}/unblock", new { note = "اعتذر" });
        Assert.Equal(200, lifted.StatusCode);
        Assert.False(lifted["blocked"].GetBoolean());

        Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments", new { slotId = (await LocalSlotAsync(5, 9)).Id })).StatusCode);

        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Entity == "patientBlock" && a.EntityId == patient.User!.Id)
            .ToListAsync());
        // Both rows carry the same instant (the clock does not move between the two calls), so the order is not the claim:
        // the claim is that the block and the unblock are both written, and the unblock keeps the admin's note.
        Assert.Equal(2, audit.Count);
        Assert.Contains(audit, a => a.Action == "patient.blocked" && a.Reason == "إساءة للموظفين");
        var unblocked = Assert.Single(audit, a => a.Action == "patient.unblocked");
        Assert.Equal("اعتذر", unblocked.Reason);
    }
}
