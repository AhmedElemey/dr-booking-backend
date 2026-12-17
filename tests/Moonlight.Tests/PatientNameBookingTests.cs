using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// A booking carries the patient's name onto the clinic's day list, and sign-in creates the account with a phone only.
// An account with no name is asked for one before its first booking, instead of arriving at the desk as "No name".
public sealed class PatientNameBookingTests(PostgresFixture db) : Phase2TestBase(db)
{
    [Fact]
    public async Task A_patient_without_a_name_is_refused_and_books_once_he_adds_one()
    {
        var patient = await World.NewPatientAsync();
        await World.WithDbAsync(async d =>
        {
            var user = await d.Users.FirstAsync(u => u.Id == patient.User!.Id);
            user.FullName = "";
            await d.SaveChangesAsync();
            return 0;
        });

        var refused = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(1))).Id });

        Assert.Equal(400, refused.StatusCode);
        Assert.Equal("PATIENT_NAME_REQUIRED", refused.Code);
        Assert.Equal("fullName", refused["field"].GetString());
        Assert.False(string.IsNullOrWhiteSpace(refused["detail"].GetString()));
        Assert.Equal(0, await World.WithDbAsync(d => d.Appointments.CountAsync(a => a.PatientUserId == patient.User!.Id)));

        // The profile is where the name goes, and the same booking then goes through.
        var named = await patient.PutAsync("/api/v1/me", new { fullName = "منى سامي" });
        Assert.Equal(200, named.StatusCode);

        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id });
        Assert.Equal(201, booked.StatusCode);
        Assert.Equal(1, await World.WithDbAsync(d => d.Appointments.CountAsync(a => a.PatientUserId == patient.User!.Id)));
    }

    [Fact]
    public async Task Booking_for_a_family_member_carries_that_members_name()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var patient = await World.NewPatientAsync();
        await World.WithDbAsync(async d =>
        {
            var user = await d.Users.FirstAsync(u => u.Id == patient.User!.Id);
            user.FullName = "";
            await d.SaveChangesAsync();
            return 0;
        });

        var member = await patient.PostAsync("/api/v1/me/family", new { fullName = "عمر", relation = "Child" });
        Assert.Equal(201, member.StatusCode);

        // The clinic reads the child's name on the visit, so the account holder's own name is not what this booking needs.
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(1))).Id, familyMemberId = member.Id });
        Assert.Equal(201, booked.StatusCode);
    }
}
