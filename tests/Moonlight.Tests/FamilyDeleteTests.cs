using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Ahmed, Dec 21, 2026: a family member who still holds a booking the clinic is expecting cannot be removed - the delete
// answered 204 and left the booking standing on a person the account could no longer see. Now it answers 409 with a
// message that says what to do, and a visit that came and went blocks nothing.
public class FamilyDeleteTests(PostgresFixture db) : Phase2TestBase(db)
{
    [Fact]
    public async Task A_member_with_an_upcoming_booking_cannot_be_removed_until_it_is_cancelled()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var patient = await World.NewPatientAsync();
        var member = await NewMemberAsync(patient);
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id, familyMemberId = member.Id });
        Assert.Equal(201, booked.StatusCode);

        var refused = await patient.DeleteAsync($"/api/v1/me/family/{member.Id}");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal(ErrorCodes.FamilyMemberHasAppointments, refused.Code);
        // The member is still on the account, and the booking is still there with them.
        Assert.Single((await patient.GetAsync("/api/v1/me/family")).Body.EnumerateArray());
        Assert.Equal(booked.Id, await World.WithDbAsync(d => d.Appointments.Where(a => a.Id == booked.Id).Select(a => a.Id).FirstAsync()));

        // Cancelling the booking is the way through.
        Assert.Equal(200, (await patient.PostAsync($"/api/v1/appointments/{booked.Id}/cancel", new { reason = "not needed" })).StatusCode);
        Assert.Equal(204, (await patient.DeleteAsync($"/api/v1/me/family/{member.Id}")).StatusCode);
        Assert.Empty((await patient.GetAsync("/api/v1/me/family")).Body.EnumerateArray());
    }

    [Fact]
    public async Task A_visit_that_has_come_and_gone_does_not_block_the_removal()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var patient = await World.NewPatientAsync();
        var member = await NewMemberAsync(patient);
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id, familyMemberId = member.Id });
        Assert.Equal(201, booked.StatusCode);

        Factory.Clock.Advance(TimeSpan.FromDays(3));

        Assert.Equal(204, (await patient.DeleteAsync($"/api/v1/me/family/{member.Id}")).StatusCode);
        // The appointment stays as history, still pointing at the member.
        Assert.Equal(1, await World.WithDbAsync(d => d.Appointments.CountAsync(a => a.FamilyMemberId == member.Id)));
    }
}
