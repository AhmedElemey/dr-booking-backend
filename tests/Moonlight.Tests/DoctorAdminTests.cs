using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// #132: the clinic's admin flag is the membership's, whatever its role. A doctor who owns his clinic administers it with
// the same account, and the flag is read from the database, so taking it away ends the access at once.
public class DoctorAdminTests(PostgresFixture db) : Phase2TestBase(db)
{
    // Set the way the console sets it: on the membership row, not in the token.
    private Task SetAdminAsync(Guid userId, bool isAdmin) => World.WithDbAsync(async d =>
    {
        var membership = await d.Memberships.FirstAsync(m => m.UserId == userId && m.ClinicId == Clinic.Id);
        membership.IsClinicAdmin = isAdmin;
        await d.SaveChangesAsync();
        return membership;
    });

    private async Task<Guid> PaidVisitAsync(Doctor doctor, TimeSpan fromNow)
    {
        var patient = await World.NewPatientAsync();
        var slot = await World.NewSlotAsync(doctor, fromNow);
        var service = await World.NewServiceAsync(doctor);
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = service.Id });
        Assert.Equal(201, booked.StatusCode);
        await CompleteAsync(booked.Id);
        var paid = await Staff.PostAsync($"/api/v1/dashboard/appointments/{booked.Id}/mark-paid");
        Assert.Equal(200, paid.StatusCode);
        return booked.Id;
    }

    [Fact]
    public async Task A_doctor_admin_reports_the_flag_and_reaches_the_admin_screens()
    {
        Enable(FeatureKeys.TeamManagement);
        await SetAdminAsync(Doctor.UserId, true);

        var me = await DoctorSession.GetAsync("/api/v1/me");
        Assert.Equal(200, me.StatusCode);
        Assert.True(me["isClinicAdmin"].GetBoolean());

        Assert.Equal(200, (await DoctorSession.GetAsync("/api/v1/dashboard/staff")).StatusCode);
    }

    [Fact]
    public async Task A_plain_doctor_is_refused_the_admin_screens()
    {
        Enable(FeatureKeys.TeamManagement);
        var me = await DoctorSession.GetAsync("/api/v1/me");
        Assert.False(me["isClinicAdmin"].GetBoolean());

        Assert.Equal(403, (await DoctorSession.GetAsync("/api/v1/dashboard/staff")).StatusCode);
    }

    // Reception without the flag is not an admin either: the flag is the whole rule, not the role.
    [Fact]
    public async Task Reception_is_refused_the_admin_screens()
    {
        Enable(FeatureKeys.TeamManagement);
        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/staff")).StatusCode);
    }

    [Fact]
    public async Task Taking_the_flag_away_ends_the_access_on_the_next_call()
    {
        Enable(FeatureKeys.TeamManagement);
        await SetAdminAsync(Doctor.UserId, true);
        Assert.Equal(200, (await DoctorSession.GetAsync("/api/v1/dashboard/staff")).StatusCode);

        await SetAdminAsync(Doctor.UserId, false);

        // The same token, no new login: the membership row decides.
        Assert.Equal(403, (await DoctorSession.GetAsync("/api/v1/dashboard/staff")).StatusCode);
    }

    [Fact]
    public async Task The_doctor_admins_revenue_is_the_whole_clinics()
    {
        Enable(FeatureKeys.Reports);
        var other = await World.NewDoctorAsync(Clinic, "Dr Other");
        await PaidVisitAsync(other, TimeSpan.FromDays(2));
        await SetAdminAsync(Doctor.UserId, true);

        const string Url = "/api/v1/dashboard/reports/revenue";
        var asClinicAdmin = await ClinicAdmin.GetAsync(Url);
        var asDoctorAdmin = await DoctorSession.GetAsync(Url);

        Assert.Equal(200, asClinicAdmin.StatusCode);
        Assert.Equal(200, asDoctorAdmin.StatusCode);
        Assert.Equal(asClinicAdmin.Body.GetRawText(), asDoctorAdmin.Body.GetRawText());
    }

    [Fact]
    public async Task The_doctor_admin_refunds_another_doctors_visit()
    {
        var other = await World.NewDoctorAsync(Clinic, "Dr Other");
        var appointmentId = await PaidVisitAsync(other, TimeSpan.FromDays(3));
        var paymentId = await World.WithDbAsync(d => d.Payments.AsNoTracking()
            .Where(p => p.AppointmentId == appointmentId).Select(p => p.Id).FirstAsync());
        await SetAdminAsync(Doctor.UserId, true);

        var refund = await DoctorSession.PostAsync($"/api/v1/dashboard/payments/{paymentId}/refund", new { reason = "refunded by the owner" });

        Assert.Equal(200, refund.StatusCode);
        Assert.Equal("Refunded", refund["status"].GetString());
    }

    // His Dec 11 decision: the clinic's own details are every staff member's to edit, so the doctor-admin change must not
    // take that away from reception.
    [Fact]
    public async Task Reception_still_edits_the_clinic_details()
    {
        var updated = await Staff.PutAsync("/api/v1/dashboard/clinic", new
        {
            nameAr = "عيادة",
            nameEn = "Clinic renamed by reception",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Cairo",
            phone = "+20221111111",
        });

        Assert.Equal(200, updated.StatusCode);
        Assert.Equal("Clinic renamed by reception", updated["nameEn"].GetString());
    }

    // The doctor-scoped rule is for a doctor acting as one: an admin doctor manages the clinic's doctors, fees and all.
    [Fact]
    public async Task The_doctor_admin_changes_another_doctors_fee_and_publishing()
    {
        var other = await World.NewDoctorAsync(Clinic, "Dr Other");
        await SetAdminAsync(Doctor.UserId, true);

        var updated = await DoctorSession.PutAsync($"/api/v1/dashboard/doctors/{other.Id}", new
        {
            nameAr = other.NameAr,
            nameEn = other.NameEn,
            specialtyId = other.SpecialtyId,
            consultationFeeEgp = 375,
            yearsExperience = 9,
        });

        Assert.Equal(200, updated.StatusCode);
        Assert.Equal(375m, await World.WithDbAsync(d => d.Doctors.Where(x => x.Id == other.Id).Select(x => x.ConsultationFeeEgp).FirstAsync()));
    }

    // The doctor who administers the clinic reaches the outbox and the insurance list; a plain doctor still gets 403,
    // and that refusal comes from the policy, so the switches are on and cannot be what answers.
    [Fact]
    public async Task The_doctor_admin_reaches_messages_and_insurance_and_a_plain_doctor_does_not()
    {
        Enable(FeatureKeys.WhatsappReminders, FeatureKeys.Insurance);
        var plain = await World.NewDoctorAsync(Clinic, "Dr Plain");
        var plainSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(plain.UserId).AsTask()))!);

        await SetAdminAsync(Doctor.UserId, true);

        Assert.Equal(200, (await DoctorSession.GetAsync("/api/v1/dashboard/messages")).StatusCode);
        Assert.Equal(200, (await DoctorSession.GetAsync("/api/v1/dashboard/insurance-providers")).StatusCode);

        Assert.Equal(403, (await plainSession.GetAsync("/api/v1/dashboard/messages")).StatusCode);
        Assert.Equal(403, (await plainSession.GetAsync("/api/v1/dashboard/insurance-providers")).StatusCode);
    }

    // The console names the clinic when a person belongs to more than one, instead of changing the oldest membership.
    [Fact]
    public async Task The_admin_toggle_names_the_clinic_when_the_person_belongs_to_two()
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());
        var second = await World.NewClinicAsync("Second clinic");
        await World.WithDbAsync(async d =>
        {
            d.Memberships.Add(new Membership { UserId = Doctor.UserId, ClinicId = second.Id, Role = UserRole.Doctor, CreatedAt = DateTime.UtcNow });
            await d.SaveChangesAsync();
            return 0;
        });

        var unnamed = await admin.PatchAsync($"/api/v1/admin/users/{Doctor.UserId}/admin", new { isAdmin = true });
        Assert.Equal(400, unnamed.StatusCode);

        var named = await admin.PatchAsync($"/api/v1/admin/users/{Doctor.UserId}/admin", new { isAdmin = true, clinicId = second.Id });
        Assert.Equal(200, named.StatusCode);
        Assert.True(named["isAdmin"].GetBoolean());
        Assert.True(await World.WithDbAsync(d => d.Memberships.Where(m => m.UserId == Doctor.UserId && m.ClinicId == second.Id).Select(m => m.IsClinicAdmin).FirstAsync()));
        Assert.False(await World.WithDbAsync(d => d.Memberships.Where(m => m.UserId == Doctor.UserId && m.ClinicId == Clinic.Id).Select(m => m.IsClinicAdmin).FirstAsync()));
    }
}
