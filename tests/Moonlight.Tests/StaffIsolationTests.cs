using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The clinic boundary on the staff records: another clinic's staff is never visible, never editable, never linkable.
public class StaffIsolationTests(PostgresFixture db) : AppointmentTestBase(db)
{
    private const string Route = "/api/v1/dashboard/staff";

    private void Set(string key, bool on)
    {
        var service = Factory.Services.GetRequiredService<FeatureService>();
        var features = service.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        features[key] = on;
        service.Apply(features, FeatureSources.Console, DateTime.UtcNow);
    }

    private MoonlightDbContext ScopedDb(ClinicScope scope) => new(
        new DbContextOptionsBuilder<MoonlightDbContext>()
            .UseNpgsql(ConnectionString)
            .UseSnakeCaseNamingConvention().Options,
        scope);

    // A second clinic with its own admin and one staff record of its own.
    private async Task<(Clinic Clinic, Session Admin, Guid StaffId)> OtherClinicAsync()
    {
        var clinic = await World.NewClinicAsync("Isolation B");
        var admin = await World.LoginAsync(await World.NewStaffAsync(clinic, isAdmin: true));
        var created = await admin.PostAsync(Route, new
        {
            fullName = "B staff",
            jobTitle = "Assistant",
            phone = "+201000000402",
            monthlySalaryEgp = 5000m,
            hiredOn = "2026-01-10",
        });
        Assert.Equal(201, created.StatusCode);
        return (clinic, admin, created.Id);
    }

    [Fact]
    public async Task Another_clinics_staff_is_not_found_for_every_route()
    {
        Set(FeatureKeys.TeamManagement, true);
        var (_, _, otherStaffId) = await OtherClinicAsync();

        Assert.Equal(404, (await ClinicAdmin.GetAsync($"{Route}/{otherStaffId}")).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.PutAsync($"{Route}/{otherStaffId}", new { jobTitle = "clinic A was here" })).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.PostAsync($"{Route}/{otherStaffId}/end", new { endedOn = "2026-03-01" })).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.PostAsync($"{Route}/{otherStaffId}/reactivate")).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.PutAsync($"{Route}/{otherStaffId}/link", new { membershipId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.DeleteAsync($"{Route}/{otherStaffId}/link")).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.GetAsync($"{Route}/{otherStaffId}/salary-history")).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.GetAsync($"{Route}/{otherStaffId}/audit")).StatusCode);

        // The row is untouched.
        var still = await World.WithDbAsync(d => d.StaffMembers.FirstAsync(s => s.Id == otherStaffId));
        Assert.Equal("Assistant", still.JobTitle);
    }

    [Fact]
    public async Task Lists_and_linkable_never_show_another_clinics_people()
    {
        Set(FeatureKeys.TeamManagement, true);
        var (_, _, otherStaffId) = await OtherClinicAsync();
        var mine = await ClinicAdmin.PostAsync(Route, new { fullName = "A staff", jobTitle = "Assistant", monthlySalaryEgp = 4000m });
        Assert.Equal(201, mine.StatusCode);

        var list = await ClinicAdmin.GetAsync(Route);
        var ids = list.Body.EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(mine.Id, ids);
        Assert.DoesNotContain(otherStaffId, ids);

        // A search that matches the other clinic's person still returns nothing of theirs.
        var search = await ClinicAdmin.GetAsync($"{Route}?q=B%20staff");
        Assert.DoesNotContain(search.Body.EnumerateArray(), s => s.GetProperty("id").GetGuid() == otherStaffId);
    }

    [Fact]
    public async Task A_staff_record_cannot_be_linked_to_another_clinics_membership()
    {
        Set(FeatureKeys.TeamManagement, true);
        var created = await ClinicAdmin.PostAsync(Route, new { fullName = "A staff", jobTitle = "Assistant", monthlySalaryEgp = 4000m });
        var (otherClinic, _, _) = await OtherClinicAsync();
        var otherMembership = await World.WithDbAsync(d => d.Memberships
            .Where(m => m.ClinicId == otherClinic.Id).Select(m => m.Id).FirstAsync());

        var link = await ClinicAdmin.PutAsync($"{Route}/{created.Id}/link", new { membershipId = otherMembership });
        Assert.Equal(404, link.StatusCode);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await ClinicAdmin.GetAsync($"{Route}/{created.Id}")).Body.GetProperty("membershipId").ValueKind);

        // And the linkable list offers only this clinic's people.
        var linkable = await ClinicAdmin.GetAsync($"{Route}/linkable");
        Assert.DoesNotContain(linkable.Body.EnumerateArray(), m => m.GetProperty("membershipId").GetGuid() == otherMembership);
    }

    [Fact]
    public async Task A_clinic_admin_of_both_clinics_reads_only_the_clinic_the_token_was_entered_for()
    {
        Set(FeatureKeys.TeamManagement, true);
        var (otherClinic, _, otherStaffId) = await OtherClinicAsync();
        var mine = await ClinicAdmin.PostAsync(Route, new { fullName = "A staff", jobTitle = "Assistant", monthlySalaryEgp = 4000m });

        // One person, admin of both clinics.
        var person = await World.NewStaffAsync(Clinic, isAdmin: true);
        await World.WithDbAsync(async d =>
        {
            d.Memberships.Add(new Membership
            {
                UserId = person.Id,
                ClinicId = otherClinic.Id,
                Role = UserRole.ClinicStaff,
                IsClinicAdmin = true,
                CreatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });

        var session = await World.LoginAsync(person);
        var intoB = Entered(session, await session.PostAsync("/api/v1/auth/clinic", new { clinicId = otherClinic.Id }));
        var inB = await intoB.GetAsync(Route);
        var idsInB = inB.Body.EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(otherStaffId, idsInB);
        Assert.DoesNotContain(mine.Id, idsInB);
        Assert.Equal(404, (await intoB.GetAsync($"{Route}/{mine.Id}")).StatusCode);

        var intoA = Entered(session, await session.PostAsync("/api/v1/auth/clinic", new { clinicId = Clinic.Id }));
        var idsInA = (await intoA.GetAsync(Route)).Body.EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(mine.Id, idsInA);
        Assert.DoesNotContain(otherStaffId, idsInA);
        Assert.Equal(404, (await intoA.GetAsync($"{Route}/{otherStaffId}")).StatusCode);
    }

    private Session Entered(Session source, Resp response)
    {
        Assert.Equal(200, response.StatusCode);
        var client = Factory.CreateClient();
        var token = response["accessToken"].GetString()!;
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return new Session(client, source.User, token, response["refreshToken"].GetString());
    }

    [Fact]
    public async Task A_context_scoped_to_one_clinic_reads_no_staff_row_of_another()
    {
        Set(FeatureKeys.TeamManagement, true);
        var (otherClinic, _, otherStaffId) = await OtherClinicAsync();
        var mine = await ClinicAdmin.PostAsync(Route, new { fullName = "A staff", jobTitle = "Assistant", monthlySalaryEgp = 4000m });
        await ClinicAdmin.PutAsync($"{Route}/{mine.Id}", new { monthlySalaryEgp = 4500m });
        await ClinicAdmin.PostAsync($"{Route}/{mine.Id}/end", new { endedOn = "2026-03-01" });

        var scopedToA = new ClinicScope();
        scopedToA.Enter(Clinic.Id);
        await using (var scoped = ScopedDb(scopedToA))
        {
            // Clinic A's own rows, and not one of clinic B's, with no Where of its own.
            var staffRows = await scoped.StaffMembers.ToListAsync();
            Assert.All(staffRows, s => Assert.Equal(Clinic.Id, s.ClinicId));
            Assert.Contains(staffRows, s => s.Id == mine.Id);
            Assert.All(await scoped.StaffSalaryHistories.ToListAsync(), h => Assert.Equal(Clinic.Id, h.ClinicId));
            Assert.All(await scoped.ClinicAuditLog.ToListAsync(), a => Assert.Equal(Clinic.Id, a.ClinicId));
        }

        var everything = new ClinicScope();
        everything.CrossClinic();
        await using (var all = ScopedDb(everything))
        {
            // Its own rows, not "one row in the whole database": the other clinic has rows too.
            Assert.Single(await all.StaffMembers.Where(s => s.Id == mine.Id).ToListAsync());
            Assert.Single(await all.StaffMembers.Where(s => s.Id == otherStaffId).ToListAsync());
            // Created today and paid a new salary today: one row for today, carrying the salary the day ended at.
            Assert.Equal(1, await all.StaffSalaryHistories.CountAsync(h => h.StaffMemberId == mine.Id));
            Assert.Equal(otherClinic.Id, (await all.StaffMembers.FirstAsync(s => s.Id == otherStaffId)).ClinicId);
        }
    }
}
