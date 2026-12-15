using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// #132: the clinic's admin flag is the membership's, whatever its role. A doctor who owns his clinic administers it with
// the same account, and the flag is read from the database, so taking it away ends the access at once.
public class DoctorAdminTests(PostgresFixture db) : AppointmentTestBase(db)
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
        var paid = await Staff.PostAsync($"/api/v1/dashboard/appointments/{booked.Id}/mark-paid");
        Assert.Equal(200, paid.StatusCode);
        return booked.Id;
    }

    [Fact]
    public async Task A_doctor_admin_reports_the_flag_and_reaches_the_admin_screens()
    {
        await SetAdminAsync(Doctor.UserId, true);

        var me = await DoctorSession.GetAsync("/api/v1/me");
        Assert.Equal(200, me.StatusCode);
        Assert.True(me["isClinicAdmin"].GetBoolean());

        Assert.Equal(200, (await DoctorSession.GetAsync("/api/v1/dashboard/team")).StatusCode);
        Assert.Equal(200, (await DoctorSession.GetAsync("/api/v1/dashboard/expenses")).StatusCode);
    }

    [Fact]
    public async Task A_plain_doctor_is_refused_the_admin_screens()
    {
        var me = await DoctorSession.GetAsync("/api/v1/me");
        Assert.False(me["isClinicAdmin"].GetBoolean());

        Assert.Equal(403, (await DoctorSession.GetAsync("/api/v1/dashboard/team")).StatusCode);
        Assert.Equal(403, (await DoctorSession.GetAsync("/api/v1/dashboard/expenses")).StatusCode);
    }

    // Reception without the flag is not an admin either: the flag is the whole rule, not the role.
    [Fact]
    public async Task Reception_is_refused_the_admin_screens()
    {
        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/team")).StatusCode);
        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/expenses")).StatusCode);
    }

    [Fact]
    public async Task Taking_the_flag_away_ends_the_access_on_the_next_call()
    {
        await SetAdminAsync(Doctor.UserId, true);
        Assert.Equal(200, (await DoctorSession.GetAsync("/api/v1/dashboard/team")).StatusCode);

        await SetAdminAsync(Doctor.UserId, false);

        // The same token, no new login: the membership row decides.
        Assert.Equal(403, (await DoctorSession.GetAsync("/api/v1/dashboard/team")).StatusCode);
    }

    [Fact]
    public async Task The_doctor_admins_revenue_is_the_whole_clinics()
    {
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
}
