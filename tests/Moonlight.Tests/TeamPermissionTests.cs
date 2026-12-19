using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Tests;

// Item 12, the backend of the team area: it answers to the clinic's matrix too. By default it is the admin's alone,
// exactly as before; the owner can hand the lists to one member or open the whole area, and no route is left outside the
// rule - which is what the sweep below is for.
public class TeamPermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task<Resp> SetMemberAsync(Guid userId, Dictionary<string, bool?> permissions) =>
        ClinicAdmin.PutAsync($"/api/v1/dashboard/permissions/members/{userId}", new { permissions });

    private async Task<Guid> StaffMemberAsync()
    {
        var created = await ClinicAdmin.PostAsync("/api/v1/dashboard/staff", new
        {
            fullName = "Nour Adel",
            jobTitle = "Assistant",
            hiredOn = DateOnly.FromDateTime(Now).ToString("yyyy-MM-dd"),
            monthlySalaryEgp = 6000m,
        });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    // Every route of the team area, read and write, refuses reception and lets the admin in.
    [Fact]
    public async Task No_team_route_is_open_to_reception_by_default()
    {
        Enable(FeatureKeys.TeamManagement);
        var staffId = await StaffMemberAsync();
        // A staff member with no schedule row answers 404 on the schedule read, which is a fact about the record and not
        // about the permission: give him one so the read is a real read.
        Assert.Equal(200, (await ClinicAdmin.PutAsync($"/api/v1/dashboard/attendance/schedule/{staffId}", new { startsAt = "09:00", endsAt = "17:00" })).StatusCode);

        var reads = new[]
        {
            "/api/v1/dashboard/staff",
            "/api/v1/dashboard/staff/linkable",
            "/api/v1/dashboard/advances",
            "/api/v1/dashboard/advances/balances",
            "/api/v1/dashboard/payslips",
            "/api/v1/dashboard/attendance",
            $"/api/v1/dashboard/attendance/schedule/{staffId}",
        };

        foreach (var route in reads)
        {
            Assert.True((await Staff.GetAsync(route)).StatusCode == 403, $"{route}: reception was not refused");
            var admin = await ClinicAdmin.GetAsync(route);
            Assert.True(admin.StatusCode == 200, $"{route}: the admin got {(int)admin.StatusCode} {admin.Code}");
        }

        var writes = new (HttpMethod Method, string Route)[]
        {
            (HttpMethod.Post, "/api/v1/dashboard/staff"),
            (HttpMethod.Post, "/api/v1/dashboard/advances"),
            (HttpMethod.Post, "/api/v1/dashboard/payslips"),
            (HttpMethod.Put, $"/api/v1/dashboard/attendance/schedule/{staffId}"),
            (HttpMethod.Delete, $"/api/v1/dashboard/team/{Staff.User!.Id}"),
        };

        foreach (var (method, route) in writes)
        {
            var refused = await Staff.SendAsync(method, route, new { });
            Assert.Equal(403, refused.StatusCode);
        }
    }

    // Ahmed, Dec 19, 2026: the owner's own record is not team.edit's. A member trusted with the team screen may edit
    // everyone else, and answers 403 on the record that carries the admin flag.
    [Fact]
    public async Task The_admins_own_record_needs_the_admin_flag_not_team_edit()
    {
        Enable(FeatureKeys.TeamManagement, FeatureKeys.CustomPermissions);
        var staffId = await StaffMemberAsync();

        // A staff record that carries the admin's membership: the owner's row on the team screen.
        var adminMembershipId = await World.WithDbAsync(d => d.Memberships
            .Where(m => m.UserId == ClinicAdmin.User!.Id && m.ClinicId == Clinic.Id)
            .Select(m => m.Id)
            .FirstAsync());
        Assert.Equal(200, (await ClinicAdmin.PutAsync($"/api/v1/dashboard/staff/{staffId}/link", new { membershipId = adminMembershipId })).StatusCode);

        // Reception gets the whole team area, writes included.
        Assert.Equal(200, (await SetMemberAsync(Staff.User!.Id, new()
        {
            [PermissionKeys.TeamView] = true,
            [PermissionKeys.TeamEdit] = true,
        })).StatusCode);
        Assert.Equal(201, (await Staff.PostAsync("/api/v1/dashboard/staff", new { fullName = "X", jobTitle = "Y" })).StatusCode);

        Assert.Equal(403, (await Staff.PutAsync($"/api/v1/dashboard/staff/{staffId}", new { fullName = "Renamed" })).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync($"/api/v1/dashboard/staff/{staffId}/end", new { })).StatusCode);
        Assert.Equal(403, (await Staff.DeleteAsync($"/api/v1/dashboard/staff/{staffId}/membership")).StatusCode);
        Assert.Equal(403, (await Staff.DeleteAsync($"/api/v1/dashboard/staff/{staffId}/link")).StatusCode);

        // The owner's own hand is enough, and the record is untouched by the refusals above.
        Assert.Equal(200, (await ClinicAdmin.PutAsync($"/api/v1/dashboard/staff/{staffId}", new { fullName = "Renamed" })).StatusCode);
        var row = await ClinicAdmin.GetAsync($"/api/v1/dashboard/staff/{staffId}");
        Assert.Equal(200, row.StatusCode);
        Assert.Equal("Renamed", row["fullName"].GetString());
    }

    [Fact]
    public async Task The_owner_can_open_the_lists_for_one_member_without_the_writes()
    {
        Enable(FeatureKeys.TeamManagement, FeatureKeys.CustomPermissions);
        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/staff")).StatusCode);

        Assert.Equal(200, (await SetMemberAsync(Staff.User!.Id, new() { [PermissionKeys.TeamView] = true })).StatusCode);

        Assert.Equal(200, (await Staff.GetAsync("/api/v1/dashboard/staff")).StatusCode);
        // team.view is the lists; adding and editing people is team.edit, which he was not given.
        Assert.Equal(403, (await Staff.PostAsync("/api/v1/dashboard/staff", new { fullName = "X", jobTitle = "Y" })).StatusCode);

        Assert.Equal(200, (await SetMemberAsync(Staff.User!.Id, new() { [PermissionKeys.TeamEdit] = true })).StatusCode);
        Assert.Equal(201, (await Staff.PostAsync("/api/v1/dashboard/staff", new { fullName = "X", jobTitle = "Y" })).StatusCode);
    }

    [Fact]
    public async Task Clearing_the_row_puts_the_member_back_on_his_role()
    {
        Enable(FeatureKeys.TeamManagement, FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await SetMemberAsync(Staff.User!.Id, new() { [PermissionKeys.TeamView] = true })).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync("/api/v1/dashboard/staff")).StatusCode);

        Assert.Equal(200, (await SetMemberAsync(Staff.User!.Id, new() { [PermissionKeys.TeamView] = null })).StatusCode);
        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/staff")).StatusCode);
    }

    // The employee's own attendance is not the team screen: it stays open to him whatever the matrix says.
    [Fact]
    public async Task A_member_still_sees_his_own_attendance()
    {
        Enable(FeatureKeys.TeamManagement, FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await SetMemberAsync(Staff.User!.Id, new() { [PermissionKeys.TeamView] = false })).StatusCode);

        // His own record is his whatever the matrix says. This reception account has no staff record, so the endpoint
        // answers 404 rather than 200; what matters is that the permission does not refuse it with 403.
        Assert.NotEqual(403, (await Staff.GetAsync("/api/v1/me/attendance")).StatusCode);
        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/attendance")).StatusCode);
    }
}
