using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Advances: money handed to someone on the team before it was earned. Not an expense, clinic admins only, and what is
// left of it is what payroll takes instalments off.
public class AdvanceTests(PostgresFixture db) : AppointmentTestBase(db)
{
    private const string Route = "/api/v1/dashboard/advances";
    private const string StaffRoute = "/api/v1/dashboard/staff";

    private void Set(string key, bool on)
    {
        var service = Factory.Services.GetRequiredService<FeatureService>();
        var features = service.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        features[key] = on;
        service.Apply(features, FeatureSources.Console, DateTime.UtcNow);
    }

    private async Task<Guid> NewStaffAsync(string name = "Nour Adel", decimal salary = 6000m)
    {
        var created = await ClinicAdmin.PostAsync(StaffRoute, new
        {
            fullName = name,
            jobTitle = "Assistant",
            monthlySalaryEgp = salary,
            hiredOn = "2026-01-15",
        });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    private async Task<Guid> GiveAsync(Guid staffId, decimal amount = 1000m, string? reason = "school fees")
    {
        var created = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = amount, reason });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    // An advance is next month's money handed over early, so it is capped at the salary on the staff record and the
    // refusal says both amounts (Ahmed, Dec 20, 2026).
    [Fact]
    public async Task An_advance_cannot_be_more_than_the_monthly_salary()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 6000m);

        var over = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 6500m });

        Assert.Equal(422, over.StatusCode);
        Assert.Equal("ADVANCE_EXCEEDS_SALARY", over.Code);
        Assert.Contains("6500", over.Body.GetProperty("detail").GetString());
        Assert.Contains("6000", over.Body.GetProperty("detail").GetString());
        Assert.Equal(6500m, over.Body.GetProperty("amountEgp").GetDecimal());
        Assert.Equal(6000m, over.Body.GetProperty("monthlySalaryEgp").GetDecimal());
        // Nothing was written: the list is still empty.
        Assert.Empty((await ClinicAdmin.GetAsync($"{Route}?staffMemberId={staffId}")).Body.EnumerateArray());

        // Exactly the salary goes through, and a pound more does not.
        Assert.Equal(201, (await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 6000m })).StatusCode);
        var again = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 6000.01m });
        Assert.Equal(422, again.StatusCode);
        Assert.Equal("ADVANCE_EXCEEDS_SALARY", again.Code);
    }

    // A staff record with no salary set carries zero: there is nothing to cap against, and the advance is not refused.
    [Fact]
    public async Task An_advance_is_not_capped_when_no_salary_is_set()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 0m);

        var created = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 4000m });

        Assert.Equal(201, created.StatusCode);
    }

    [Fact]
    public async Task An_admin_hands_an_advance_and_it_is_listed_with_what_is_left_and_an_audit_row()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync();

        var created = await ClinicAdmin.PostAsync(Route, new
        {
            staffMemberId = staffId,
            amountEgp = 1500.50m,
            givenOn = "2026-03-01",
            reason = "school fees",
        });

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(1500.50m, created.Body.GetProperty("amountEgp").GetDecimal());
        Assert.Equal("2026-03-01", created.Body.GetProperty("givenOn").GetString());
        Assert.Equal("Open", created.Body.GetProperty("status").GetString());
        Assert.Equal(0m, created.Body.GetProperty("repaidEgp").GetDecimal());
        Assert.Equal(1500.50m, created.Body.GetProperty("outstandingEgp").GetDecimal());
        Assert.Equal("Nour Adel", created.Body.GetProperty("staffName").GetString());

        var list = await ClinicAdmin.GetAsync($"{Route}?staffMemberId={staffId}");
        Assert.Equal(200, list.StatusCode);
        Assert.Single(list.Body.EnumerateArray());
        Assert.Equal(created.Id, list.Body.EnumerateArray().First().GetProperty("id").GetGuid());

        // Money given is written down in the clinic audit, with the amount and the day.
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog
            .Where(a => a.Entity == "staffAdvance" && a.EntityId == created.Id)
            .ToListAsync());
        var row = Assert.Single(audit);
        Assert.Equal("given", row.Action);
        Assert.Contains("1500.5", row.AfterJson!);
    }

    [Fact]
    public async Task An_advance_needs_a_positive_amount_with_two_decimals_and_someone_on_the_team()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync();

        var zero = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 0m });
        Assert.Equal(400, zero.StatusCode);
        Assert.Equal("VALIDATION_FAILED", zero.Code);

        var threeDecimals = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 10.005m });
        Assert.Equal(400, threeDecimals.StatusCode);

        var noOne = await ClinicAdmin.PostAsync(Route, new { amountEgp = 500m });
        Assert.Equal(400, noOne.StatusCode);

        // A staff member of another clinic is not found, never forbidden.
        var stranger = await ClinicAdmin.PostAsync(Route, new { staffMemberId = Guid.NewGuid(), amountEgp = 500m });
        Assert.Equal(404, stranger.StatusCode);
    }

    [Fact]
    public async Task A_day_more_than_one_day_ahead_is_refused_and_the_default_is_today()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync();

        var far = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 500m, givenOn = "2027-01-01" });
        Assert.Equal(400, far.StatusCode);
        Assert.Equal("VALIDATION_FAILED", far.Code);

        var today = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 500m });
        Assert.Equal(201, today.StatusCode);
        Assert.False(string.IsNullOrEmpty(today.Body.GetProperty("givenOn").GetString()));
    }

    [Fact]
    public async Task Someone_who_has_left_cannot_be_given_an_advance()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync();
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{StaffRoute}/{staffId}/end", new { endedOn = "2026-02-01", reason = "left" })).StatusCode);

        var created = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 500m });
        Assert.Equal(400, created.StatusCode);
        Assert.Equal("VALIDATION_FAILED", created.Code);
    }

    [Fact]
    public async Task Cancelling_takes_the_advance_out_of_the_balances_and_writes_the_reason_down()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync();
        var advanceId = await GiveAsync(staffId);

        var balances = await ClinicAdmin.GetAsync($"{Route}/balances");
        Assert.Equal(200, balances.StatusCode);
        Assert.Contains(balances.Body.EnumerateArray(), b => b.GetProperty("staffMemberId").GetGuid() == staffId);

        var noReason = await ClinicAdmin.PostAsync($"{Route}/{advanceId}/cancel", new { });
        Assert.Equal(400, noReason.StatusCode);

        var cancelled = await ClinicAdmin.PostAsync($"{Route}/{advanceId}/cancel", new { reason = "the money came back" });
        Assert.Equal(200, cancelled.StatusCode);
        Assert.Equal("Cancelled", cancelled.Body.GetProperty("status").GetString());
        Assert.Equal("the money came back", cancelled.Body.GetProperty("cancelledReason").GetString());

        var after = await ClinicAdmin.GetAsync($"{Route}/balances");
        Assert.DoesNotContain(after.Body.EnumerateArray(), b => b.GetProperty("staffMemberId").GetGuid() == staffId);

        var audit = await World.WithDbAsync(d => d.ClinicAuditLog
            .Where(a => a.Entity == "staffAdvance" && a.EntityId == advanceId && a.Action == "cancelled")
            .ToListAsync());
        Assert.Equal("the money came back", Assert.Single(audit).Reason);
    }

    [Fact]
    public async Task An_advance_is_cancelled_once_and_not_after_an_instalment_is_taken()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync();
        var advanceId = await GiveAsync(staffId);

        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/{advanceId}/cancel", new { reason = "back" })).StatusCode);
        var again = await ClinicAdmin.PostAsync($"{Route}/{advanceId}/cancel", new { reason = "back" });
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("ADVANCE_NOT_OPEN", again.Code);

        // An advance payroll has already taken an instalment off cannot be cancelled: the money is partly back.
        var paidBack = await GiveAsync(staffId, 900m);
        await World.WithDbAsync(async d =>
        {
            var advance = await d.StaffAdvances.FirstAsync(a => a.Id == paidBack);
            d.StaffAdvanceRepayments.Add(new StaffAdvanceRepayment
            {
                ClinicId = advance.ClinicId,
                StaffMemberId = advance.StaffMemberId,
                StaffAdvanceId = advance.Id,
                AmountEgp = 300m,
                TakenOn = advance.GivenOn,
                CreatedByUserId = advance.CreatedByUserId,
                CreatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });

        var refused = await ClinicAdmin.PostAsync($"{Route}/{paidBack}/cancel", new { reason = "back" });
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("ADVANCE_HAS_REPAYMENTS", refused.Code);

        // What is left is the amount minus the instalment, not the amount.
        var one = await ClinicAdmin.GetAsync($"{Route}/{paidBack}");
        Assert.Equal(300m, one.Body.GetProperty("repaidEgp").GetDecimal());
        Assert.Equal(600m, one.Body.GetProperty("outstandingEgp").GetDecimal());
    }

    [Fact]
    public async Task The_switch_off_and_every_role_below_a_clinic_admin_are_refused()
    {
        Set(FeatureKeys.TeamManagement, false);
        var off = await ClinicAdmin.GetAsync(Route);
        Assert.Equal(403, off.StatusCode);
        Assert.Equal("FEATURE_DISABLED", off.Code);

        Set(FeatureKeys.TeamManagement, true);
        var reception = await World.LoginAsync(await World.NewStaffAsync(Clinic, isAdmin: false));
        Assert.Equal(403, (await reception.GetAsync(Route)).StatusCode);
        Assert.Equal(403, (await reception.GetAsync($"{Route}/balances")).StatusCode);

        var doctor = await World.NewDoctorAsync(Clinic, "Doc A");
        var doctorSession = await World.LoginAsync(await World.WithDbAsync(d => d.Users.FirstAsync(u => u.Id == doctor.UserId)));
        Assert.Equal(403, (await doctorSession.GetAsync(Route)).StatusCode);
    }

    // An advance is cash out of the drawer on the day it is given, so the cash close counts it in money out and it
    // carries the same one-million cap as every other amount there (Claude, Dec 24, 2026).
    [Fact]
    public async Task An_advance_above_the_money_cap_is_refused_and_the_cap_itself_is_given()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 1_000_000m);

        var over = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 1_000_001m });
        Assert.Equal(400, over.StatusCode);
        Assert.Equal("VALIDATION_FAILED", over.Code);

        var atCap = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, amountEgp = 1_000_000m });
        Assert.Equal(201, atCap.StatusCode);
    }
}
