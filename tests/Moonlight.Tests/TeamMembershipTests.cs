using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

/// <summary>
/// Taking a person off a clinic's team. The membership is the login; the staff record is the employment. Only the first
/// goes, and only a clinic admin can take it, so the salary, the advances, the attendance and everything the person
/// wrote stay behind with their name on it.
/// </summary>
public class TeamMembershipTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task<Resp> Remove(Session session, Guid userId) =>
        session.DeleteAsync($"/api/v1/dashboard/team/{userId}");

    private async Task<ClinicAuditEntry> LastAuditAsync(Guid clinicId, string entity, string action) =>
        await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == clinicId && a.Entity == entity && a.Action == action)
            .OrderByDescending(a => a.CreatedAt)
            .FirstAsync());

    [Fact]
    public async Task Reception_cannot_take_anyone_off_the_clinic()
    {
        Enable(FeatureKeys.TeamManagement);
        var member = await World.NewStaffAsync(Clinic);

        var response = await Remove(Staff, member.Id);

        Assert.Equal(403, response.StatusCode);
        Assert.True(await World.WithDbAsync(d => d.Memberships.AnyAsync(m => m.UserId == member.Id && m.ClinicId == Clinic.Id)));
    }

    [Fact]
    public async Task The_clinic_admin_cannot_remove_themselves()
    {
        Enable(FeatureKeys.TeamManagement);

        var response = await Remove(ClinicAdmin, ClinicAdmin.User!.Id);

        Assert.Equal(422, response.StatusCode);
        Assert.True(await World.WithDbAsync(d => d.Memberships.AnyAsync(m => m.UserId == ClinicAdmin.User!.Id && m.ClinicId == Clinic.Id)));
    }

    [Fact]
    public async Task A_clinic_always_keeps_one_admin()
    {
        Enable(FeatureKeys.TeamManagement);
        var secondAdmin = await World.NewStaffAsync(Clinic, isAdmin: true);
        var secondAdminSession = await World.LoginAsync(secondAdmin);

        // Two admins: one of them can be taken off by the other.
        Assert.Equal(204, (await Remove(ClinicAdmin, secondAdmin.Id)).StatusCode);

        // One admin left. They cannot take themselves off either, so the clinic always has someone who can add the next
        // person back.
        var remaining = await World.WithDbAsync(d => d.Memberships
            .Where(m => m.ClinicId == Clinic.Id && m.IsClinicAdmin)
            .Select(m => m.UserId).ToListAsync());
        Assert.Single(remaining);
        Assert.Equal(422, (await Remove(ClinicAdmin, ClinicAdmin.User!.Id)).StatusCode);
        Assert.True(await World.WithDbAsync(d => d.Memberships.AnyAsync(m => m.UserId == remaining[0] && m.ClinicId == Clinic.Id)));
    }

    [Fact]
    public async Task A_doctor_with_patients_booked_is_refused_with_the_count()
    {
        Enable(FeatureKeys.TeamManagement);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(3), Doctor);
        await World.BookAsync(patient, slot);

        var refused = await Remove(ClinicAdmin, Doctor.UserId);

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("MEMBER_HAS_APPOINTMENTS", refused.Code);
        Assert.Contains("1 appointment", refused["detail"].GetString()!);

        // Once the booking is cancelled the doctor can be taken off.
        var appointment = await World.WithDbAsync(d => d.Appointments.Where(a => a.SlotId == slot.Id).FirstAsync());
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Dash(appointment.Id)}/cancel", new { reason = "test" })).StatusCode);
        Assert.Equal(204, (await Remove(ClinicAdmin, Doctor.UserId)).StatusCode);
    }

    [Fact]
    public async Task The_login_ends_with_the_membership_and_the_history_stays()
    {
        Enable(FeatureKeys.TeamManagement);
        var doctorSession = DoctorSession;
        var doctorId = Doctor.UserId;

        // A visit the doctor completed: it is his record and keeps his name after he is off the clinic.
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2), Doctor);
        var appointmentId = await World.BookAsync(patient, slot);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(appointmentId)}/complete")).StatusCode);

        // The doctor's staff record, found through the membership it points at.
        var staffRow = await World.WithDbAsync(async d =>
        {
            var membership = await d.Memberships.AsNoTracking().FirstOrDefaultAsync(m => m.UserId == doctorId && m.ClinicId == Clinic.Id);
            return membership is null
                ? Guid.Empty
                : await d.StaffMembers.Where(s => s.ClinicId == Clinic.Id && s.MembershipId == membership.Id).Select(s => s.Id).FirstOrDefaultAsync();
        });
        var removed = await Remove(ClinicAdmin, doctorId);
        Assert.Equal(204, removed.StatusCode);

        // The token that was working a moment ago answers 403, and the refresh is refused, so the session is over.
        Assert.Equal(403, (await doctorSession.GetAsync(Dash(appointmentId))).StatusCode);
        Assert.Equal(401,
            (await World.Anonymous().PostAsync("/api/v1/auth/refresh", new { refreshToken = doctorSession.RefreshToken })).StatusCode);

        // The membership is gone; the staff record is not.
        Assert.False(await World.WithDbAsync(d => d.Memberships.AnyAsync(m => m.UserId == doctorId && m.ClinicId == Clinic.Id)));
        if (staffRow != Guid.Empty)
        {
            var staff = await World.WithDbAsync(d => d.StaffMembers.AsNoTracking().FirstAsync(s => s.Id == staffRow));
            Assert.Null(staff.MembershipId);
        }

        // The completed visit still names the doctor who saw the patient.
        var detail = await ClinicAdmin.GetAsync(Dash(appointmentId));
        Assert.Equal(200, detail.StatusCode);
        Assert.Contains("Dr Test", detail.Body.GetRawText());

        // And the clinic's own audit says who was taken off, by whom.
        var audit = await LastAuditAsync(Clinic.Id, "membership", "removed");
        Assert.Equal(doctorId, audit.EntityId);
        Assert.Equal(ClinicAdmin.User!.Id, audit.ActorUserId);
    }

    [Fact]
    public async Task The_team_screen_removes_the_login_by_the_staff_record()
    {
        Enable(FeatureKeys.TeamManagement);
        var member = await World.NewStaffAsync(Clinic);
        var staffId = await World.WithDbAsync(async d =>
        {
            var membership = await d.Memberships.AsNoTracking().FirstAsync(m => m.UserId == member.Id && m.ClinicId == Clinic.Id);
            var row = new StaffMember
            {
                ClinicId = Clinic.Id,
                FullName = "Team member",
                JobTitle = "Assistant",
                MonthlySalaryEgp = 4000m,
                HiredOn = DateOnly.FromDateTime(Factory.Clock.UtcNow),
                MembershipId = membership.Id,
                CreatedAt = Factory.Clock.UtcNow,
                UpdatedAt = Factory.Clock.UtcNow,
            };
            d.StaffMembers.Add(row);
            await d.SaveChangesAsync();
            return row.Id;
        });

        var removed = await ClinicAdmin.DeleteAsync($"/api/v1/dashboard/staff/{staffId}/membership");

        Assert.Equal(204, removed.StatusCode);
        Assert.False(await World.WithDbAsync(d => d.Memberships.AnyAsync(m => m.UserId == member.Id && m.ClinicId == Clinic.Id)));
        // The record stays, without the login it used to point at.
        var staff = await World.WithDbAsync(d => d.StaffMembers.AsNoTracking().FirstAsync(x => x.Id == staffId));
        Assert.Null(staff.MembershipId);
        Assert.Equal(4000m, staff.MonthlySalaryEgp);

        // A record that never had a login says so instead of pretending it removed something.
        var noLogin = await World.WithDbAsync(async d =>
        {
            var row = new StaffMember
            {
                ClinicId = Clinic.Id,
                FullName = "No login",
                JobTitle = "Assistant",
                MonthlySalaryEgp = 3000m,
                HiredOn = DateOnly.FromDateTime(Factory.Clock.UtcNow),
                CreatedAt = Factory.Clock.UtcNow,
                UpdatedAt = Factory.Clock.UtcNow,
            };
            d.StaffMembers.Add(row);
            await d.SaveChangesAsync();
            return row.Id;
        });
        Assert.Equal(422, (await ClinicAdmin.DeleteAsync($"/api/v1/dashboard/staff/{noLogin}/membership")).StatusCode);
    }

    [Fact]
    public async Task A_removed_doctor_leaves_the_public_list_and_cannot_be_booked()
    {
        Enable(FeatureKeys.TeamManagement);
        var slot = await SlotAsync(TimeSpan.FromHours(4), Doctor);
        Assert.Equal(200, (await World.Anonymous().GetAsync($"/api/v1/doctors/{Doctor.Id}")).StatusCode);

        Assert.Equal(204, (await Remove(ClinicAdmin, Doctor.UserId)).StatusCode);

        // Off the public list and off his own page: nobody can find him to book.
        var list = await World.Anonymous().GetAsync("/api/v1/doctors");
        Assert.DoesNotContain(Doctor.Id.ToString(), list.Body.GetRawText());
        Assert.Equal(404, (await World.Anonymous().GetAsync($"/api/v1/doctors/{Doctor.Id}")).StatusCode);

        // And the slot he was still offering is gone, so the booking is refused rather than taken.
        var patient = await World.NewPatientAsync();
        var attempt = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id });
        Assert.NotEqual(201, attempt.StatusCode);
        Assert.False(await World.WithDbAsync(d => d.Slots.AnyAsync(x => x.Id == slot.Id)));
    }

    [Fact]
    public async Task A_slot_whose_only_booking_was_cancelled_is_blocked_not_left_open()
    {
        Enable(FeatureKeys.TeamManagement);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(5), Doctor);
        var appointment = await World.BookAsync(patient, slot);
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Dash(appointment)}/cancel", new { reason = "test" })).StatusCode);

        Assert.Equal(204, (await Remove(ClinicAdmin, Doctor.UserId)).StatusCode);

        // The cancelled booking is history and stays; the slot it sat in is closed so nobody books on a doctor who is
        // no longer at the clinic.
        var stored = await World.WithDbAsync(d => d.Slots.AsNoTracking().FirstAsync(x => x.Id == slot.Id));
        Assert.Equal(SlotStatus.Blocked, stored.Status);
        var cancelled = await World.WithDbAsync(d => d.Appointments.AsNoTracking().FirstAsync(a => a.Id == appointment));
        Assert.Equal(AppointmentStatus.Cancelled, cancelled.Status);

        // And the staff cannot book on it any more.
        var staffAttempt = await Staff.PostAsync("/api/v1/dashboard/appointments", new
        {
            patientUserId = patient.User!.Id,
            slotId = slot.Id,
        });
        Assert.NotEqual(201, staffAttempt.StatusCode);
    }

    [Fact]
    public async Task A_removed_doctor_leaves_the_doctors_screen()
    {
        Enable(FeatureKeys.TeamManagement);
        Assert.Contains(Doctor.Id.ToString(), (await ClinicAdmin.GetAsync("/api/v1/dashboard/doctors")).Body.GetRawText());

        Assert.Equal(204, (await Remove(ClinicAdmin, Doctor.UserId)).StatusCode);

        // Off the doctors screen: the list is the team as it stands, not everyone who ever worked here.
        var list = await ClinicAdmin.GetAsync("/api/v1/dashboard/doctors");
        Assert.Equal(200, list.StatusCode);
        Assert.DoesNotContain(Doctor.Id.ToString(), list.Body.GetRawText());

        // The row itself is still there: his record is not the membership.
        Assert.True(await World.WithDbAsync(d => d.Doctors.AnyAsync(x => x.Id == Doctor.Id)));
    }

    [Fact]
    public async Task A_doctor_who_is_off_the_clinic_cannot_be_published_again()
    {
        Enable(FeatureKeys.TeamManagement);
        Assert.Equal(204, (await Remove(ClinicAdmin, Doctor.UserId)).StatusCode);

        // The row he left behind cannot go back on the public site from the dashboard.
        var refused = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            nameAr = Doctor.NameAr,
            nameEn = Doctor.NameEn,
            specialtyId = Doctor.SpecialtyId,
            isPublished = true,
        });
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("DOCTOR_NOT_ON_CLINIC", refused.Code);
        Assert.False(await World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == Doctor.Id).Select(x => x.IsPublished).FirstAsync()));

        // Everything else on his row is still the clinic admin's to edit.
        var bio = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            nameAr = Doctor.NameAr,
            nameEn = Doctor.NameEn,
            bioEn = "Left the clinic in December",
            specialtyId = Doctor.SpecialtyId,
        });
        Assert.Equal(200, bio.StatusCode);
    }

    [Fact]
    public async Task The_doctors_list_carries_the_user_a_removal_is_addressed_to()
    {
        Enable(FeatureKeys.TeamManagement);

        var list = await ClinicAdmin.GetAsync("/api/v1/dashboard/doctors");

        Assert.Equal(200, list.StatusCode);
        var mine = list.Body.EnumerateArray().First(d => d.GetProperty("id").GetGuid() == Doctor.Id);
        Assert.Equal(Doctor.UserId, mine.GetProperty("userId").GetGuid());
    }
}
