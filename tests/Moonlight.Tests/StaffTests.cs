using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The clinic's staff records: who can reach them, what a change writes down, and what the salary history is.
public class StaffTests(PostgresFixture db) : AppointmentTestBase(db)
{
    private const string Route = "/api/v1/dashboard/staff";

    private void Set(string key, bool on)
    {
        var service = Factory.Services.GetRequiredService<FeatureService>();
        var features = service.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        features[key] = on;
        service.Apply(features, FeatureSources.Console, DateTime.UtcNow);
    }

    private static object NewStaff(string name = "Nour Adel", decimal salary = 6000m) => new
    {
        fullName = name,
        jobTitle = "Assistant",
        phone = "+201000000401",
        monthlySalaryEgp = salary,
        hiredOn = "2026-01-15",
        notes = "joined in January",
    };

    private Task<Guid> MembershipOfAsync(User user) =>
        World.WithDbAsync(d => d.Memberships.Where(m => m.UserId == user.Id).Select(m => m.Id).FirstAsync());

    private async Task<Guid> CreateStaffAsync(Session admin, string name = "Nour Adel", decimal salary = 6000m)
    {
        var created = await admin.PostAsync(Route, NewStaff(name, salary));
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    [Fact]
    public async Task An_admin_creates_staff_without_a_login_and_the_first_salary_is_history()
    {
        Set(FeatureKeys.TeamManagement, true);

        var created = await ClinicAdmin.PostAsync(Route, NewStaff());
        Assert.Equal(201, created.StatusCode);
        Assert.Equal("Nour Adel", created["fullName"].GetString());
        Assert.Equal("Active", created["status"].GetString());
        Assert.Equal(6000m, created["monthlySalaryEgp"].GetDecimal());
        Assert.Equal("+201000000401", created["phone"].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, created.Body.GetProperty("membershipId").ValueKind);

        var id = created.Id;
        var row = Assert.Single(await World.WithDbAsync(d => d.StaffSalaryHistories.Where(h => h.StaffMemberId == id).ToListAsync()));
        Assert.Equal(6000m, row.MonthlySalaryEgp);
        Assert.Equal(new DateOnly(2026, 1, 15), row.EffectiveFrom);
        Assert.Equal(Clinic.Id, row.ClinicId);

        var audit = Assert.Single(await World.WithDbAsync(d => d.ClinicAuditLog.Where(a => a.EntityId == id).ToListAsync()));
        Assert.Equal("created", audit.Action);
        Assert.Equal(Clinic.Id, audit.ClinicId);
        Assert.Null(audit.BeforeJson);
        Assert.Contains("Nour Adel", audit.AfterJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_salary_change_adds_a_history_row_and_the_audit_holds_before_and_after()
    {
        Set(FeatureKeys.TeamManagement, true);
        var id = await CreateStaffAsync(ClinicAdmin);

        var updated = await ClinicAdmin.PutAsync($"{Route}/{id}", new { monthlySalaryEgp = 7500m, jobTitle = "Senior assistant" });
        Assert.Equal(200, updated.StatusCode);
        Assert.Equal(7500m, updated["monthlySalaryEgp"].GetDecimal());

        var rows = (await ClinicAdmin.GetAsync($"{Route}/{id}/salary-history")).Body.EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(6000m, rows[0].GetProperty("monthlySalaryEgp").GetDecimal());
        Assert.Equal(7500m, rows[1].GetProperty("monthlySalaryEgp").GetDecimal());

        var entries = (await ClinicAdmin.GetAsync($"{Route}/{id}/audit")).Body.EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);
        var change = entries.Single(e => e.GetProperty("action").GetString() == "updated");
        Assert.Equal(6000m, SalaryIn(change, "beforeJson"));
        Assert.Equal(7500m, SalaryIn(change, "afterJson"));

        // A change that leaves the salary alone writes no history row.
        await ClinicAdmin.PutAsync($"{Route}/{id}", new { jobTitle = "Team lead" });
        Assert.Equal(2, await World.WithDbAsync(d => d.StaffSalaryHistories.CountAsync(h => h.StaffMemberId == id)));
    }

    [Fact]
    public async Task Ending_and_reactivating_are_audited_and_a_left_member_is_listed_by_status()
    {
        Set(FeatureKeys.TeamManagement, true);
        var id = await CreateStaffAsync(ClinicAdmin);

        var ended = await ClinicAdmin.PostAsync($"{Route}/{id}/end", new { endedOn = "2026-03-01", reason = "left the city" });
        Assert.Equal(200, ended.StatusCode);
        Assert.Equal("Left", ended["status"].GetString());
        Assert.Equal("2026-03-01", ended["endedOn"].GetString());

        var left = await ClinicAdmin.GetAsync($"{Route}?status=Left");
        Assert.Contains(left.Body.EnumerateArray(), row => row.GetProperty("id").GetGuid() == id);
        var active = await ClinicAdmin.GetAsync($"{Route}?status=Active");
        Assert.DoesNotContain(active.Body.EnumerateArray(), row => row.GetProperty("id").GetGuid() == id);

        var reactivated = await ClinicAdmin.PostAsync($"{Route}/{id}/reactivate");
        Assert.Equal(200, reactivated.StatusCode);
        Assert.Equal("Active", reactivated["status"].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, reactivated.Body.GetProperty("endedOn").ValueKind);

        var entries = (await ClinicAdmin.GetAsync($"{Route}/{id}/audit")).Body.EnumerateArray().ToList();
        var actions = entries.Select(e => e.GetProperty("action").GetString()).ToList();
        Assert.Contains("ended", actions);
        Assert.Contains("reactivated", actions);
        var endEntry = entries.First(e => e.GetProperty("action").GetString() == "ended");
        Assert.Equal("left the city", endEntry.GetProperty("reason").GetString());
    }

    private static decimal SalaryIn(System.Text.Json.JsonElement entry, string field) =>
        System.Text.Json.JsonDocument.Parse(entry.GetProperty(field).GetString()!).RootElement
            .GetProperty("monthlySalaryEgp").GetDecimal();

    [Fact]
    public async Task Two_salary_changes_on_the_same_day_rewrite_that_days_row()
    {
        Set(FeatureKeys.TeamManagement, true);

        // No hiredOn: the record and its first salary start today, which is also the day of the changes.
        var created = await ClinicAdmin.PostAsync(Route, new { fullName = "Same Day", jobTitle = "Assistant", monthlySalaryEgp = 5000m });
        Assert.Equal(201, created.StatusCode);
        var id = created.Id;
        var hiredOn = (await World.WithDbAsync(d => d.StaffMembers.FirstAsync(s => s.Id == id))).HiredOn;

        Assert.Equal(200, (await ClinicAdmin.PutAsync($"{Route}/{id}", new { monthlySalaryEgp = 5500m })).StatusCode);
        var second = await ClinicAdmin.PutAsync($"{Route}/{id}", new { monthlySalaryEgp = 6000m });
        Assert.Equal(200, second.StatusCode);
        Assert.Equal(6000m, second["monthlySalaryEgp"].GetDecimal());

        // One row for that date, carrying the salary the day ended at: no unique violation, no 500.
        var row = Assert.Single(await World.WithDbAsync(d => d.StaffSalaryHistories.Where(h => h.StaffMemberId == id).ToListAsync()));
        Assert.Equal(6000m, row.MonthlySalaryEgp);
        Assert.Equal(hiredOn, row.EffectiveFrom);

        // Both changes are still written down.
        var actions = (await ClinicAdmin.GetAsync($"{Route}/{id}/audit")).Body.EnumerateArray()
            .Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Equal(2, actions.Count(a => a == "updated"));
    }

    [Fact]
    public async Task Setting_the_hiring_date_to_today_with_a_new_salary_in_one_request_keeps_one_row()
    {
        Set(FeatureKeys.TeamManagement, true);
        var today = ClinicTime.LocalDate(Now, Cairo);
        var yesterday = today.AddDays(-1);
        var created = await ClinicAdmin.PostAsync(Route, new
        {
            fullName = "Moved Today",
            jobTitle = "Assistant",
            monthlySalaryEgp = 5000m,
            hiredOn = yesterday.ToString("yyyy-MM-dd"),
        });
        Assert.Equal(201, created.StatusCode);
        var id = created.Id;

        // Both in one request: the first row moves to today and takes the new salary. One row, not two on the same date.
        var updated = await ClinicAdmin.PutAsync($"{Route}/{id}", new
        {
            hiredOn = today.ToString("yyyy-MM-dd"),
            monthlySalaryEgp = 7000m,
        });
        Assert.Equal(200, updated.StatusCode);
        Assert.Equal(7000m, updated["monthlySalaryEgp"].GetDecimal());

        var row = Assert.Single(await World.WithDbAsync(d => d.StaffSalaryHistories.Where(h => h.StaffMemberId == id).ToListAsync()));
        Assert.Equal(today, row.EffectiveFrom);
        Assert.Equal(7000m, row.MonthlySalaryEgp);
        Assert.Equal(today, (await World.WithDbAsync(d => d.StaffMembers.FirstAsync(s => s.Id == id))).HiredOn);
    }

    [Fact]
    public async Task Moving_the_hiring_date_moves_the_first_salary_row_with_it()
    {
        Set(FeatureKeys.TeamManagement, true);
        var id = await CreateStaffAsync(ClinicAdmin);

        var moved = await ClinicAdmin.PutAsync($"{Route}/{id}", new { hiredOn = "2026-02-01" });
        Assert.Equal(200, moved.StatusCode);
        Assert.Equal(new DateOnly(2026, 2, 1), (await World.WithDbAsync(d => d.StaffMembers.FirstAsync(s => s.Id == id))).HiredOn);

        // The first salary is the salary on the hiring date, so it follows the date instead of staying behind.
        var row = Assert.Single(await World.WithDbAsync(d => d.StaffSalaryHistories.Where(h => h.StaffMemberId == id).ToListAsync()));
        Assert.Equal(new DateOnly(2026, 2, 1), row.EffectiveFrom);
        Assert.Equal(6000m, row.MonthlySalaryEgp);
    }

    [Fact]
    public async Task A_patient_membership_is_not_a_team_account_to_link()
    {
        Set(FeatureKeys.TeamManagement, true);
        var id = await CreateStaffAsync(ClinicAdmin);
        var patient = await World.NewPatientAsync();
        var patientMembership = await World.WithDbAsync(async d =>
        {
            var membership = new Membership
            {
                UserId = patient.User!.Id,
                ClinicId = Clinic.Id,
                Role = UserRole.Patient,
                CreatedAt = Now,
            };
            d.Memberships.Add(membership);
            await d.SaveChangesAsync();
            return membership.Id;
        });

        var refused = await ClinicAdmin.PutAsync($"{Route}/{id}/link", new { membershipId = patientMembership });
        Assert.Equal(400, refused.StatusCode);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await ClinicAdmin.GetAsync($"{Route}/{id}")).Body.GetProperty("membershipId").ValueKind);
    }

    [Fact]
    public async Task Linking_uses_a_membership_of_the_same_clinic_only_and_twice_is_409()
    {
        Set(FeatureKeys.TeamManagement, true);
        var id = await CreateStaffAsync(ClinicAdmin);
        var otherClinic = await World.NewClinicAsync("Staff Link Other");
        var otherMembership = await MembershipOfAsync(await World.NewStaffAsync(otherClinic));

        // A membership of another clinic is not found: the id must not say it exists.
        Assert.Equal(404, (await ClinicAdmin.PutAsync($"{Route}/{id}/link", new { membershipId = otherMembership })).StatusCode);

        var membership = await MembershipOfAsync(await World.NewStaffAsync(Clinic));
        var linked = await ClinicAdmin.PutAsync($"{Route}/{id}/link", new { membershipId = membership });
        Assert.Equal(200, linked.StatusCode);
        Assert.Equal(membership, linked["membershipId"].GetGuid());

        // The same membership again, and the same membership on a second record, both refuse.
        Assert.Equal(409, (await ClinicAdmin.PutAsync($"{Route}/{id}/link", new { membershipId = membership })).StatusCode);
        var second = await CreateStaffAsync(ClinicAdmin, "Hala Samir");
        var taken = await ClinicAdmin.PutAsync($"{Route}/{second}/link", new { membershipId = membership });
        Assert.Equal(409, taken.StatusCode);
        Assert.Equal("STAFF_LINK_EXISTS", taken.Code);

        // Linkable lists the people who could still be linked, never the one already taken, never another clinic's.
        var ids = (await ClinicAdmin.GetAsync($"{Route}/linkable")).Body.EnumerateArray()
            .Select(m => m.GetProperty("membershipId").GetGuid()).ToList();
        Assert.DoesNotContain(membership, ids);
        Assert.DoesNotContain(otherMembership, ids);

        var unlinked = await ClinicAdmin.DeleteAsync($"{Route}/{id}/link");
        Assert.Equal(200, unlinked.StatusCode);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, unlinked.Body.GetProperty("membershipId").ValueKind);
        var afterUnlink = await ClinicAdmin.GetAsync($"{Route}/linkable");
        Assert.Contains(afterUnlink.Body.EnumerateArray(), m => m.GetProperty("membershipId").GetGuid() == membership);
    }

    [Fact]
    public async Task Only_a_clinic_admin_reaches_the_staff_routes()
    {
        Set(FeatureKeys.TeamManagement, true);
        var id = await CreateStaffAsync(ClinicAdmin);
        var patient = await World.NewPatientAsync();
        var anonymous = World.Anonymous();

        // Each route with the method it answers, so a refusal is the permission gate and not 405.
        var calls = new (HttpMethod Method, string Url, object? Body)[]
        {
            (HttpMethod.Get, Route, null),
            (HttpMethod.Post, Route, NewStaff()),
            (HttpMethod.Get, $"{Route}/{id}", null),
            (HttpMethod.Put, $"{Route}/{id}", new { jobTitle = "x" }),
            (HttpMethod.Post, $"{Route}/{id}/end", new { endedOn = "2026-03-01" }),
            (HttpMethod.Post, $"{Route}/{id}/reactivate", new { }),
            (HttpMethod.Put, $"{Route}/{id}/link", new { membershipId = Guid.NewGuid() }),
            (HttpMethod.Delete, $"{Route}/{id}/link", null),
            (HttpMethod.Get, $"{Route}/linkable", null),
            (HttpMethod.Get, $"{Route}/{id}/salary-history", null),
            (HttpMethod.Get, $"{Route}/{id}/audit", null),
        };

        foreach (var (method, url, body) in calls)
        {
            // Reception that is not an admin: 403 on every route.
            Assert.Equal(403, (await Staff.SendAsync(method, url, body)).StatusCode);
            // A doctor never reaches the dashboard's staff surface at all.
            Assert.Equal(403, (await DoctorSession.SendAsync(method, url, body)).StatusCode);
            // A patient and an anonymous caller do not get past the role gate.
            Assert.Equal(403, (await patient.SendAsync(method, url, body)).StatusCode);
            Assert.Equal(401, (await anonymous.SendAsync(method, url, body)).StatusCode);
        }
    }

    [Fact]
    public async Task With_the_flag_off_every_staff_route_is_closed()
    {
        Set(FeatureKeys.TeamManagement, false);
        var id = Guid.NewGuid();

        foreach (var url in new[] { Route, $"{Route}/{id}", $"{Route}/{id}/audit", $"{Route}/{id}/salary-history", $"{Route}/linkable" })
        {
            var response = await ClinicAdmin.GetAsync(url);
            Assert.Equal(403, response.StatusCode);
            Assert.Equal("FEATURE_DISABLED", response.Code);
        }

        var create = await ClinicAdmin.PostAsync(Route, NewStaff());
        Assert.Equal(403, create.StatusCode);
        Assert.Equal("FEATURE_DISABLED", create.Code);
    }

    [Fact]
    public async Task The_record_is_validated_before_it_is_written()
    {
        Set(FeatureKeys.TeamManagement, true);
        var inFiveDays = DateOnly.FromDateTime(Now).AddDays(5).ToString("yyyy-MM-dd");

        Assert.Equal(400, (await ClinicAdmin.PostAsync(Route, new { jobTitle = "Assistant" })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PostAsync(Route, new { fullName = "Nour", monthlySalaryEgp = -1m })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PostAsync(Route, new { fullName = "Nour", monthlySalaryEgp = 10.123m })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PostAsync(Route, new { fullName = "Nour", phone = "12345" })).StatusCode);
        Assert.Equal(400, (await ClinicAdmin.PostAsync(Route, new { fullName = "Nour", hiredOn = inFiveDays })).StatusCode);

        var id = await CreateStaffAsync(ClinicAdmin);
        // Ending before the hiring date is refused.
        Assert.Equal(400, (await ClinicAdmin.PostAsync($"{Route}/{id}/end", new { endedOn = "2025-12-01" })).StatusCode);
    }

    // C5: a salary is paid out as a payslip's net, which the cash close counts as an expense, so the salary carries the
    // same one-million cap as every other money amount there.
    [Fact]
    public async Task A_salary_above_the_money_cap_is_refused_and_the_cap_itself_is_kept()
    {
        Set(FeatureKeys.TeamManagement, true);

        var over = await ClinicAdmin.PostAsync(Route, NewStaff(salary: 1_000_001m));
        Assert.Equal(400, over.StatusCode);

        var atTheCap = await ClinicAdmin.PostAsync(Route, NewStaff(salary: 1_000_000m));
        Assert.Equal(201, atTheCap.StatusCode);
        Assert.Equal(1_000_000m, atTheCap["monthlySalaryEgp"].GetDecimal());

        // An edit is refused on the same rule.
        Assert.Equal(400, (await ClinicAdmin.PutAsync($"{Route}/{atTheCap.Id}", new { monthlySalaryEgp = 1_000_001m })).StatusCode);
    }
}
