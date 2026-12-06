using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The clinic's attendance: the schedule that decides who is expected and when, the entries that record who came, and the
// lateness and absence the report reads off the two. Lateness and absence are never money here.
public class AttendanceTests(PostgresFixture db) : AppointmentTestBase(db)
{
    private const string Route = "/api/v1/dashboard/attendance";
    private const string StaffRoute = "/api/v1/dashboard/staff";

    private void TeamManagement(bool on = true)
    {
        var service = Factory.Services.GetRequiredService<FeatureService>();
        var features = service.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        features[FeatureKeys.TeamManagement] = on;
        service.Apply(features, FeatureSources.Console, DateTime.UtcNow);
    }

    /// <summary>Clinic wall-clock on a given day, as the clock the service reads.</summary>
    private static DateTimeOffset CairoAt(string day, int hour, int minute = 0) =>
        new(TimeZoneInfo.ConvertTimeToUtc(DateOnly.Parse(day).ToDateTime(new TimeOnly(hour, minute)), Cairo));

    private async Task<Guid> NewStaffMemberAsync(string? phone = null)
    {
        var created = await ClinicAdmin.PostAsync(StaffRoute, new
        {
            fullName = "Hoda Sami",
            jobTitle = "Reception",
            phone = phone ?? "+201000000402",
            monthlySalaryEgp = 5000m,
            hiredOn = "2026-02-01",
        });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    private Task<Guid> MembershipOfAsync(Guid userId) =>
        World.WithDbAsync(d => d.Memberships.Where(m => m.UserId == userId).Select(m => m.Id).FirstAsync());

    [Fact]
    public async Task A_schedule_change_starts_on_its_own_date_and_one_date_holds_one_row()
    {
        TeamManagement();
        var id = await NewStaffMemberAsync();

        var first = await ClinicAdmin.PutAsync($"{Route}/schedule/{id}", new { startsAt = "09:00", endsAt = "17:00", graceMinutes = 15, effectiveFrom = "2026-02-01" });
        Assert.Equal(200, first.StatusCode);
        var second = await ClinicAdmin.PutAsync($"{Route}/schedule/{id}", new { startsAt = "10:00", endsAt = "18:00", effectiveFrom = "2026-03-01" });
        Assert.Equal(200, second.StatusCode);

        // A second change on the same date rewrites that date's row and keeps what the request leaves out.
        var rewritten = await ClinicAdmin.PutAsync($"{Route}/schedule/{id}", new { startsAt = "10:30", effectiveFrom = "2026-03-01" });
        Assert.Equal(200, rewritten.StatusCode);
        Assert.Equal("10:30", rewritten["startsAt"].GetString());
        Assert.Equal("18:00", rewritten["endsAt"].GetString());
        Assert.Equal(15, rewritten["graceMinutes"].GetInt32());

        var rows = await World.WithDbAsync(d => d.WorkSchedules.Where(s => s.StaffMemberId == id).OrderBy(s => s.EffectiveFrom).ToListAsync());
        Assert.Equal(2, rows.Count);
        Assert.Equal(new DateOnly(2026, 3, 1), rows[1].EffectiveFrom);
        Assert.Equal(new TimeOnly(10, 30), rows[1].StartsAt);
    }

    [Fact]
    public async Task Late_minutes_start_after_the_grace_and_the_day_adds_up_its_entries()
    {
        TeamManagement();
        var id = await NewStaffMemberAsync();
        await ClinicAdmin.PutAsync($"{Route}/schedule/{id}", new { startsAt = "09:00", endsAt = "17:00", graceMinutes = 10, effectiveFrom = "2026-02-01" });

        // Monday 2 March: in at 09:25, which is 25 minutes after the start and 15 past the grace.
        Factory.Clock.Set(CairoAt("2026-03-02", 9, 25));
        Assert.Equal(201, (await ClinicAdmin.PostAsync($"{Route}/check-in", new { staffMemberId = id })).StatusCode);
        Factory.Clock.Set(CairoAt("2026-03-02", 13, 0));
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/check-out", new { staffMemberId = id })).StatusCode);

        // Back in the afternoon: a second entry the same day, and the day is their sum.
        Factory.Clock.Set(CairoAt("2026-03-02", 14, 0));
        Assert.Equal(201, (await ClinicAdmin.PostAsync($"{Route}/check-in", new { staffMemberId = id })).StatusCode);
        Factory.Clock.Set(CairoAt("2026-03-02", 17, 0));
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/check-out", new { staffMemberId = id })).StatusCode);

        var report = await ClinicAdmin.GetAsync($"{Route}?from=2026-03-02&to=2026-03-02&staffMemberId={id}");
        Assert.Equal(200, report.StatusCode);
        var person = Assert.Single(report.Body.EnumerateArray());
        Assert.Equal(15, person.GetProperty("lateMinutes").GetInt32());
        Assert.Equal(215 + 180, person.GetProperty("minutesWorked").GetInt32());
        Assert.Equal(0, person.GetProperty("absentDays").GetInt32());
        var day = Assert.Single(person.GetProperty("days").EnumerateArray());
        Assert.True(day.GetProperty("scheduled").GetBoolean());
        Assert.Equal(2, day.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task A_second_check_in_while_one_is_open_is_refused_and_so_is_a_check_out_with_nothing_open()
    {
        TeamManagement();
        var id = await NewStaffMemberAsync();
        Factory.Clock.Set(CairoAt("2026-03-02", 9, 0));

        Assert.Equal(201, (await ClinicAdmin.PostAsync($"{Route}/check-in", new { staffMemberId = id })).StatusCode);
        var second = await ClinicAdmin.PostAsync($"{Route}/check-in", new { staffMemberId = id });
        Assert.Equal(409, second.StatusCode);
        Assert.Equal("INVALID_TRANSITION", second.Body.GetProperty("code").GetString());

        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/check-out", new { staffMemberId = id })).StatusCode);
        var again = await ClinicAdmin.PostAsync($"{Route}/check-out", new { staffMemberId = id });
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("INVALID_TRANSITION", again.Body.GetProperty("code").GetString());

        var entries = await World.WithDbAsync(d => d.AttendanceEntries.Where(a => a.StaffMemberId == id).ToListAsync());
        Assert.Single(entries);
    }

    [Fact]
    public async Task An_admin_can_close_the_entry_of_somebody_who_has_left_but_nobody_clocks_them_in_again()
    {
        TeamManagement();
        Factory.Clock.Set(CairoAt("2026-03-02", 9, 0));
        var id = await NewStaffMemberAsync();
        Assert.Equal(201, (await ClinicAdmin.PostAsync($"{Route}/check-in", new { staffMemberId = id })).StatusCode);

        // They left the same day with the entry still open. Closing it is the fix, not a refusal.
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{StaffRoute}/{id}/end", new { endedOn = "2026-03-02", reason = "left" })).StatusCode);
        Factory.Clock.Set(CairoAt("2026-03-02", 17, 0));
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/check-out", new { staffMemberId = id })).StatusCode);

        var entries = await World.WithDbAsync(d => d.AttendanceEntries.Where(a => a.StaffMemberId == id).ToListAsync());
        var entry = Assert.Single(entries);
        Assert.NotNull(entry.CheckedOutAt);
        Assert.Equal(480, (entry.CheckedOutAt!.Value - entry.CheckedInAt).TotalMinutes);

        // Coming back in is still refused: they are not on the team any more.
        Assert.Equal(409, (await ClinicAdmin.PostAsync($"{Route}/check-in", new { staffMemberId = id })).StatusCode);
    }

    [Fact]
    public async Task A_correction_that_lands_inside_an_entry_already_recorded_is_refused()
    {
        TeamManagement();
        Factory.Clock.Set(CairoAt("2026-03-02", 9, 0));
        var id = await NewStaffMemberAsync();
        Assert.Equal(201, (await ClinicAdmin.PostAsync($"{Route}/check-in", new { staffMemberId = id })).StatusCode);
        Factory.Clock.Set(CairoAt("2026-03-02", 15, 0));
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/check-out", new { staffMemberId = id })).StatusCode);

        // 10:00 sits inside the 09:00-15:00 entry, so a correction there would count the same hour twice.
        var inside = await ClinicAdmin.PostAsync($"{Route}/check-in", new
        {
            staffMemberId = id,
            at = CairoAt("2026-03-02", 10).ToString("O"),
            reason = "forgot to clock in",
        });
        Assert.Equal(409, inside.StatusCode);
        Assert.Equal("INVALID_TRANSITION", inside.Body.GetProperty("code").GetString());

        // 16:00 is after it, so the same correction goes through.
        Factory.Clock.Set(CairoAt("2026-03-02", 18, 0));
        var after = await ClinicAdmin.PostAsync($"{Route}/check-in", new
        {
            staffMemberId = id,
            at = CairoAt("2026-03-02", 16).ToString("O"),
            reason = "forgot to clock in again",
        });
        Assert.Equal(201, after.StatusCode);
    }

    [Fact]
    public async Task A_corrected_check_out_cannot_reach_into_another_entry()
    {
        TeamManagement();
        Factory.Clock.Set(CairoAt("2026-03-02", 9, 0));
        var id = await NewStaffMemberAsync();
        Assert.Equal(201, (await ClinicAdmin.PostAsync($"{Route}/check-in", new { staffMemberId = id })).StatusCode);
        Factory.Clock.Set(CairoAt("2026-03-02", 12, 0));
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/check-out", new { staffMemberId = id })).StatusCode);

        // A corrected check-in before that entry leaves a second one open, and a corrected check-out that reaches past
        // 09:00 would count the morning twice.
        Factory.Clock.Set(CairoAt("2026-03-02", 18, 0));
        var earlier = await ClinicAdmin.PostAsync($"{Route}/check-in", new
        {
            staffMemberId = id,
            at = CairoAt("2026-03-02", 8, 0).ToString("O"),
            reason = "forgot to clock in",
        });
        Assert.Equal(201, earlier.StatusCode);

        var overlapping = await ClinicAdmin.PostAsync($"{Route}/check-out", new
        {
            staffMemberId = id,
            at = CairoAt("2026-03-02", 13, 0).ToString("O"),
            reason = "forgot to clock out",
        });
        Assert.Equal(409, overlapping.StatusCode);
        Assert.Equal("INVALID_TRANSITION", overlapping.Body.GetProperty("code").GetString());

        // Closing it before the morning entry starts goes through.
        var fine = await ClinicAdmin.PostAsync($"{Route}/check-out", new
        {
            staffMemberId = id,
            at = CairoAt("2026-03-02", 8, 30).ToString("O"),
            reason = "forgot to clock out",
        });
        Assert.Equal(200, fine.StatusCode);
    }

    [Fact]
    public async Task A_correction_keeps_the_offset_it_was_sent_with_and_a_bare_clock_is_refused()
    {
        TeamManagement();
        Factory.Clock.Set(CairoAt("2026-03-03", 9, 0));
        var id = await NewStaffMemberAsync();

        // 10:00 in Cairo, written with its +02:00 offset. Stored as that instant, which is 08:00 UTC, not 10:00 UTC.
        var created = await ClinicAdmin.PostAsync($"{Route}/check-in", new
        {
            staffMemberId = id,
            at = "2026-03-02T10:00:00+02:00",
            reason = "forgot to clock in",
        });
        Assert.Equal(201, created.StatusCode);
        var stored = created.Body.GetProperty("checkedInAt").GetDateTime().ToUniversalTime();
        Assert.Equal(new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc), stored);

        // A clock with no offset is a guess at which one was meant, so the request is refused rather than assumed.
        var bare = await ClinicAdmin.PostAsync($"{Route}/check-in", new
        {
            staffMemberId = id,
            at = "2026-03-02T18:00:00",
            reason = "forgot to clock in",
        });
        Assert.Equal(400, bare.StatusCode);

        // An offset does not make an impossible date readable: it is still the client's mistake, not a server fault.
        var impossible = await ClinicAdmin.PostAsync($"{Route}/check-in", new
        {
            staffMemberId = id,
            at = "2026-13-45T10:00:00Z",
            reason = "forgot to clock in",
        });
        Assert.Equal(400, impossible.StatusCode);
    }

    [Fact]
    public async Task An_absence_counts_only_for_days_before_today_that_the_schedule_expects_and_the_hire_dates_cover()
    {
        TeamManagement();
        var id = await NewStaffMemberAsync(); // hired 2026-02-01
        await ClinicAdmin.PutAsync($"{Route}/schedule/{id}", new { startsAt = "09:00", endsAt = "17:00", effectiveFrom = "2026-02-01" });
        Factory.Clock.Set(CairoAt("2026-03-02", 8, 0)); // today is Monday 2 March

        var report = await ClinicAdmin.GetAsync($"{Route}?from=2026-02-26&to=2026-03-02&staffMemberId={id}");
        Assert.Equal(200, report.StatusCode);
        var person = Assert.Single(report.Body.EnumerateArray());

        // Thursday 26 February and Sunday 1 March were working days nobody came to. Friday and Saturday are the weekend,
        // and today is not an absence yet.
        Assert.Equal(2, person.GetProperty("absentDays").GetInt32());
        var days = person.GetProperty("days").EnumerateArray().ToList();
        Assert.DoesNotContain(days, d => d.GetProperty("workDate").GetString() == "2026-02-27");
        Assert.DoesNotContain(days, d => d.GetProperty("workDate").GetString() == "2026-02-28");
        Assert.False(days.Single(d => d.GetProperty("workDate").GetString() == "2026-03-02").GetProperty("absent").GetBoolean());
    }

    [Fact]
    public async Task My_attendance_is_the_account_linked_to_the_record_and_nobody_elses()
    {
        TeamManagement();
        var staffId = await NewStaffMemberAsync(Staff.User!.Phone);
        var membershipId = await MembershipOfAsync(Staff.User.Id);
        Assert.Equal(200, (await ClinicAdmin.PutAsync($"{StaffRoute}/{staffId}/link", new { membershipId })).StatusCode);

        Assert.Equal(201, (await Staff.PostAsync("/api/v1/me/attendance/check-in", new { })).StatusCode);

        var mine = await Staff.GetAsync("/api/v1/me/attendance");
        Assert.Equal(200, mine.StatusCode);
        Assert.Equal(1, mine.Body.GetProperty("days")[0].GetProperty("entries").GetArrayLength());

        // Another account at the same clinic that no staff record is linked to has no attendance to read.
        var other = await World.LoginAsync(await World.NewStaffAsync(Clinic));
        var theirs = await other.GetAsync("/api/v1/me/attendance");
        Assert.Equal(404, theirs.StatusCode);
    }
}
