using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Notifications;
using Moonlight.Api.Features.WaitingList;

namespace Moonlight.Tests;

public class WaitingListTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task<Resp> JoinAsync(Session patient, DateOnly date, object? extra = null) =>
        patient.PostAsync("/api/v1/waiting-list", new { doctorId = Doctor.Id, date = date.ToString("yyyy-MM-dd") });

    private async Task<Session> DevicePatientAsync()
    {
        var patient = await World.NewPatientAsync();
        await RegisterDeviceAsync(patient);
        return patient;
    }

    private Task<List<OutboundMessage>> OutboxAsync(Guid userId, string kind) =>
        World.WithDbAsync(d => d.OutboundMessages.AsNoTracking().Where(m => m.UserId == userId && m.Kind == kind).ToListAsync());

    [Fact]
    public async Task Join_list_and_cancel_and_duplicate_conflict()
    {
        Enable(FeatureKeys.WaitingList);
        var patient = await World.NewPatientAsync();
        var date = Today(Now).AddDays(3);

        var joined = await JoinAsync(patient, date);
        Assert.Equal(201, joined.StatusCode);
        Assert.Equal("Waiting", joined["status"].GetString());

        var duplicate = await JoinAsync(patient, date);
        Assert.Equal(409, duplicate.StatusCode);
        Assert.Equal("ALREADY_WAITING", duplicate.Code);

        var mine = await patient.GetAsync("/api/v1/waiting-list");
        var entry = Assert.Single(mine.Body.EnumerateArray());
        Assert.Equal(Doctor.Id, entry.GetProperty("doctor").GetProperty("id").GetGuid());

        var dashboard = await Staff.GetAsync($"/api/v1/dashboard/waiting-list?doctorId={Doctor.Id}&status=Waiting");
        Assert.Single(dashboard.Body.EnumerateArray());

        Assert.Equal(204, (await patient.DeleteAsync($"/api/v1/waiting-list/{joined.Id}")).StatusCode);
        Assert.Equal(201, (await JoinAsync(patient, date)).StatusCode); // can rejoin once cancelled
    }

    [Fact]
    public async Task Cancelling_a_booking_notifies_waiting_entries_of_that_doctor_and_day_only()
    {
        Enable(FeatureKeys.WaitingList);
        var slot = await LocalSlotAsync(3, 10);
        var date = ClinicTime.LocalDate(slot.StartsAt, Cairo);
        var booker = await World.NewPatientAsync();
        var id = await World.BookAsync(booker, slot);
        var waiting1 = await DevicePatientAsync();
        var waiting2 = await DevicePatientAsync();
        var elsewhere = await DevicePatientAsync();
        var first = await JoinAsync(waiting1, date);
        await JoinAsync(waiting2, date);
        await JoinAsync(elsewhere, date.AddDays(1));

        Assert.Equal(200, (await booker.PostAsync($"{Patient(id)}/cancel")).StatusCode);

        Assert.Single(await OutboxAsync(waiting1.User!.Id, "waitlist.slot-opened"));
        Assert.Single(await OutboxAsync(waiting2.User!.Id, "waitlist.slot-opened"));
        Assert.Empty(await OutboxAsync(elsewhere.User!.Id, "waitlist.slot-opened"));
        var mine = await waiting1.GetAsync("/api/v1/waiting-list");
        Assert.Equal("Notified", Assert.Single(mine.Body.EnumerateArray()).GetProperty("status").GetString());
        Assert.Equal(first.Id, Assert.Single(mine.Body.EnumerateArray()).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Booking_that_doctor_on_that_day_marks_the_entry_booked()
    {
        Enable(FeatureKeys.WaitingList);
        var patient = await World.NewPatientAsync();
        var date = Today(Now).AddDays(3);
        await JoinAsync(patient, date);

        // The slot is published after the join: the day had nothing open when the patient asked to be told, which is
        // the only case the list takes now.
        var slot = await LocalSlotAsync(3, 10);
        await World.BookAsync(patient, slot);

        var mine = await patient.GetAsync("/api/v1/waiting-list");
        Assert.Equal("Booked", Assert.Single(mine.Body.EnumerateArray()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Joining_a_day_that_still_has_open_slots_is_refused()
    {
        Enable(FeatureKeys.WaitingList);
        var slot = await LocalSlotAsync(3, 10);
        var date = ClinicTime.LocalDate(slot.StartsAt, Cairo);
        var patient = await World.NewPatientAsync();

        var refused = await JoinAsync(patient, date);
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("DAY_HAS_OPEN_SLOTS", refused.Code);
        Assert.Empty(await World.WithDbAsync(d => d.WaitingListEntries.AsNoTracking().Where(w => w.PatientUserId == patient.User!.Id).ToListAsync()));

        // The same day once the slot is taken is exactly what the list is for.
        await World.BookAsync(await World.NewPatientAsync(), slot);
        Assert.Equal(201, (await JoinAsync(patient, date)).StatusCode);
    }

    [Fact]
    public async Task A_clinic_holiday_is_not_held_against_the_join()
    {
        Enable(FeatureKeys.WaitingList, FeatureKeys.HolidayCalendar);
        var slot = await LocalSlotAsync(3, 10);
        var date = ClinicTime.LocalDate(slot.StartsAt, Cairo);
        var patient = await World.NewPatientAsync();

        // The day still has an Open slot, which would refuse the join. A clinic holiday takes the date out of the day
        // list, so the patient cannot book it at all and waiting for it is the only thing left to do.
        var holiday = await Staff.PostAsync("/api/v1/dashboard/holidays", new { date = date.ToString("yyyy-MM-dd"), nameAr = "عطلة", nameEn = "Holiday" });
        Assert.Equal(201, holiday.StatusCode);

        Assert.Equal(201, (await JoinAsync(patient, date)).StatusCode);
    }

    [Fact]
    public async Task A_slot_that_starts_inside_the_booking_lead_time_does_not_keep_the_day_open()
    {
        Enable(FeatureKeys.WaitingList);
        // The public day list hides a slot that starts sooner than the booking lead time, so the waiting list must not
        // treat it as a slot the patient could have booked instead.
        var slot = await SlotAsync(TimeSpan.FromMinutes(10));
        var date = ClinicTime.LocalDate(slot.StartsAt, Cairo);
        var patient = await World.NewPatientAsync();

        Assert.Equal(201, (await JoinAsync(patient, date)).StatusCode);
    }

    [Fact]
    public async Task New_slot_and_unblock_notify_and_the_notification_is_sent_once()
    {
        Enable(FeatureKeys.WaitingList);
        var date = Today(Now).AddDays(4);
        var patient = await DevicePatientAsync();
        await JoinAsync(patient, date);

        var created = await Staff.PostAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/slots", new { startsAt = Cairo10(date), endsAt = Cairo10(date).AddMinutes(30) });
        Assert.Equal(201, created.StatusCode);
        Assert.Single(await OutboxAsync(patient.User!.Id, "waitlist.slot-opened"));

        // A second slot does not re-notify an already Notified entry.
        await Staff.PostAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/slots", new { startsAt = Cairo10(date).AddMinutes(30), endsAt = Cairo10(date).AddMinutes(60) });
        Assert.Single(await OutboxAsync(patient.User!.Id, "waitlist.slot-opened"));
    }

    private static DateTime Cairo10(DateOnly date)
    {
        Assert.True(ClinicTime.TryLocalToUtc(date.ToDateTime(new TimeOnly(10, 0)), Cairo, out var utc));
        return utc;
    }

    [Fact]
    public async Task Manual_notify_and_nightly_expiry()
    {
        Enable(FeatureKeys.WaitingList);
        var patient = await DevicePatientAsync();
        var joined = await JoinAsync(patient, Today(Now).AddDays(1));

        var notified = await Staff.PostAsync($"/api/v1/dashboard/waiting-list/{joined.Id}/notify");
        Assert.Equal(200, notified.StatusCode);
        Assert.Single(await OutboxAsync(patient.User!.Id, "waitlist.slot-opened"));

        Factory.Clock.Advance(TimeSpan.FromDays(3));
        using (var scope = Factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<WaitingListService>().ExpireAsync(CancellationToken.None);
        }

        var status = await World.WithDbAsync(d => d.WaitingListEntries.AsNoTracking().Where(w => w.Id == joined.Id).Select(w => w.Status).FirstAsync());
        Assert.Equal(WaitingListStatus.Expired, status);
    }

    [Fact]
    public async Task Patients_cannot_see_or_cancel_each_others_entries()
    {
        Enable(FeatureKeys.WaitingList);
        var owner = await World.NewPatientAsync();
        var other = await World.NewPatientAsync();
        var joined = await JoinAsync(owner, Today(Now).AddDays(2));

        Assert.Equal(404, (await other.DeleteAsync($"/api/v1/waiting-list/{joined.Id}")).StatusCode);
        Assert.Empty((await other.GetAsync("/api/v1/waiting-list")).Body.EnumerateArray());
    }
}

public class FamilyTests(PostgresFixture db) : Phase2TestBase(db)
{
    [Fact]
    public async Task Family_member_crud_and_limit_of_ten()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var owner = await World.NewPatientAsync();

        var created = await owner.PostAsync("/api/v1/me/family", new { fullName = "Omar", relation = "Child", dateOfBirth = "2018-05-01", gender = "Male" });
        Assert.Equal(201, created.StatusCode);
        var updated = await owner.PutAsync($"/api/v1/me/family/{created.Id}", new { fullName = "Omar A", relation = "Child" });
        Assert.Equal("Omar A", updated["fullName"].GetString());
        Assert.Single((await owner.GetAsync("/api/v1/me/family")).Body.EnumerateArray());

        for (var i = 1; i < 10; i++)
        {
            Assert.Equal(201, (await owner.PostAsync("/api/v1/me/family", new { fullName = "M" + i, relation = "Other" })).StatusCode);
        }

        var eleventh = await owner.PostAsync("/api/v1/me/family", new { fullName = "Extra", relation = "Other" });
        Assert.Equal(422, eleventh.StatusCode);

        Assert.Equal(204, (await owner.DeleteAsync($"/api/v1/me/family/{created.Id}")).StatusCode);
        var invalid = await owner.PostAsync("/api/v1/me/family", new { fullName = "", relation = "Child" });
        Assert.Equal(400, invalid.StatusCode);
    }

    [Fact]
    public async Task A_family_member_name_is_at_most_100_characters()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var owner = await World.NewPatientAsync();

        var atLimit = new string('م', 100);
        var created = await owner.PostAsync("/api/v1/me/family", new { fullName = atLimit, relation = "Child" });
        Assert.Equal(201, created.StatusCode);
        Assert.Equal(atLimit, created["fullName"].GetString());

        var over = await owner.PostAsync("/api/v1/me/family", new { fullName = new string('م', 101), relation = "Child" });
        Assert.Equal(400, over.StatusCode);
        Assert.Equal("VALIDATION_FAILED", over.Code);
        Assert.Contains("at most 100", over["errors"].GetProperty("fullName")[0].GetString()!);

        // The same rule on an edit, and a refused edit leaves the stored name alone.
        var member = await NewMemberAsync(owner, "Omar");
        var refused = await owner.PutAsync($"/api/v1/me/family/{member.Id}", new { fullName = new string('م', 101), relation = "Child" });
        Assert.Equal(400, refused.StatusCode);
        var stored = (await owner.GetAsync("/api/v1/me/family")).Body.EnumerateArray().Single(m => m.GetProperty("id").GetGuid() == member.Id);
        Assert.Equal("Omar", stored.GetProperty("fullName").GetString());
    }

    [Fact]
    public async Task A_family_member_name_cannot_be_only_digits()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var owner = await World.NewPatientAsync();

        foreach (var digits in new[] { "123456", "١٢٣٤٥٦", "010-1234" })
        {
            var refused = await owner.PostAsync("/api/v1/me/family", new { fullName = digits, relation = "Child" });
            Assert.Equal(400, refused.StatusCode);
            Assert.Equal("VALIDATION_FAILED", refused.Code);
            Assert.Contains("cannot be only digits", refused["errors"].GetProperty("fullName")[0].GetString()!);
        }

        Assert.Empty((await owner.GetAsync("/api/v1/me/family")).Body.EnumerateArray());

        // The same rule on an edit, and a name that only contains digits somewhere is still a name.
        var member = await NewMemberAsync(owner, "Omar");
        Assert.Equal(400, (await owner.PutAsync($"/api/v1/me/family/{member.Id}", new { fullName = "١٢٣٤٥٦", relation = "Child" })).StatusCode);
        Assert.Equal(200, (await owner.PutAsync($"/api/v1/me/family/{member.Id}", new { fullName = "Omar 2", relation = "Child" })).StatusCode);
    }

    [Fact]
    public async Task Booking_for_a_member_stores_it_and_the_caps_count_the_whole_account()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var owner = await World.NewPatientAsync();
        var omar = await NewMemberAsync(owner);
        var sara = await NewMemberAsync(owner, "Sara");

        var self = await owner.PostAsync("/api/v1/appointments", new { slotId = (await LocalSlotAsync(2, 10)).Id });
        Assert.Equal(201, self.StatusCode);

        // Same doctor, same day: the owner is limited, a family member is not.
        var at15 = await LocalSlotAsync(2, 15);
        var sameDaySelf = await owner.PostAsync("/api/v1/appointments", new { slotId = at15.Id });
        Assert.Equal("BOOKING_LIMIT", sameDaySelf.Code);
        var forOmar = await owner.PostAsync("/api/v1/appointments", new { slotId = at15.Id, familyMemberId = omar.Id });
        Assert.Equal(201, forOmar.StatusCode);
        Assert.Equal("Omar", forOmar["familyMember"].GetProperty("fullName").GetString());
        Assert.Equal("Child", forOmar["familyMember"].GetProperty("relation").GetString());

        // ... but not twice for Omar.
        var at16 = await LocalSlotAsync(2, 16);
        var again = await owner.PostAsync("/api/v1/appointments", new { slotId = at16.Id, familyMemberId = omar.Id });
        Assert.Equal("BOOKING_LIMIT", again.Code);
        Assert.Equal(201, (await owner.PostAsync("/api/v1/appointments", new { slotId = at16.Id, familyMemberId = sara.Id })).StatusCode);

        // Three in this clinic is the account's whole allowance: a member cannot take a fourth.
        var fourth = await owner.PostAsync("/api/v1/appointments", new { slotId = (await LocalSlotAsync(3, 11)).Id, familyMemberId = sara.Id });
        Assert.Equal("BOOKING_LIMIT", fourth.Code);

        var dash = await Staff.GetAsync(Dash(forOmar.Id));
        Assert.Equal("Omar", dash["familyMember"].GetProperty("fullName").GetString());
        Assert.Equal(owner.User!.Id, dash["patient"].GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Another_users_family_member_cannot_be_booked_for()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var owner = await World.NewPatientAsync();
        var stranger = await World.NewPatientAsync();
        var omar = await NewMemberAsync(owner);

        var response = await stranger.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id, familyMemberId = omar.Id });

        Assert.True(response.StatusCode >= 400, response.StatusCode.ToString());
        Assert.Empty(await World.WithDbAsync(d => d.Appointments.Where(a => a.FamilyMemberId == omar.Id).ToListAsync()));
    }
}
