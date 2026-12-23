using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The platform's billing record (F12.1, Dec 22, 2026): a clinic's plan, when it renews, and the payments recorded by hand
// from the console. A payment moves the renewal one period forward from the day already due, a lapsed plan is a flag and
// nothing else, and only a platform admin may read or write any of it.
public class ClinicSubscriptionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Console = "/api/v1/console";

    private async Task<Session> ConsoleAdminAsync() => await World.ConsoleSessionAsync((await World.NewAdminAsync()).Phone);

    private static string Subscription(Guid clinicId) => $"{Console}/clinics/{clinicId}/subscription";

    private DateOnly LocalToday => ClinicTime.LocalDate(Factory.Clock.UtcNow, Cairo);

    private static DateOnly Day(JsonElement body, string name) => DateOnly.Parse(body.GetProperty(name).GetString()!, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task A_payment_moves_the_renewal_one_period_forward_from_the_day_already_due()
    {
        var console = await ConsoleAdminAsync();
        var set = await console.PutAsync(Subscription(Clinic.Id), new
        {
            planName = "Basic",
            amountEgp = 500m,
            period = "Monthly",
            startsOn = "2026-11-01",
            renewsOn = "2026-12-01",
        });
        Assert.Equal(200, set.StatusCode);
        Assert.Equal("Active", set["status"].GetString());
        Assert.Equal("Monthly", set["period"].GetString());
        Assert.Equal(500m, set["amountEgp"].GetDecimal());

        // The money arrives after the day it was due: the renewal moves from 1 December, not from today, so the clinic
        // never loses the days it was late by.
        var paid = await console.PostAsync($"{Subscription(Clinic.Id)}/payments", new { amountEgp = 500m, method = "InstaPay", reference = "TRX-77" });
        Assert.Equal(200, paid.StatusCode);
        Assert.Equal(new DateOnly(2027, 1, 1), Day(paid.Body, "renewsOn"));
        Assert.Equal(1, paid["paymentsCount"].GetInt32());
        Assert.Equal(500m, paid["paidEgp"].GetDecimal());

        // A second payment moves it one more period, again from the day it stood at.
        var again = await console.PostAsync($"{Subscription(Clinic.Id)}/payments", new { amountEgp = 500m });
        Assert.Equal(200, again.StatusCode);
        Assert.Equal(new DateOnly(2027, 2, 1), Day(again.Body, "renewsOn"));

        // A yearly plan moves a year, not a month.
        Assert.Equal(200, (await console.PutAsync(Subscription(Clinic.Id), new { period = "Yearly" })).StatusCode);
        var yearly = await console.PostAsync($"{Subscription(Clinic.Id)}/payments", new { amountEgp = 6000m, method = "Transfer" });
        Assert.Equal(200, yearly.StatusCode);
        Assert.Equal(new DateOnly(2028, 2, 1), Day(yearly.Body, "renewsOn"));
    }

    [Fact]
    public async Task A_payment_row_keeps_who_recorded_it_and_when()
    {
        var console = await ConsoleAdminAsync();
        Assert.Equal(200, (await console.PutAsync(Subscription(Clinic.Id), new { planName = "Pro", amountEgp = 900m, period = "Monthly" })).StatusCode);

        var paidOn = LocalToday.AddDays(-2);
        var paid = await console.PostAsync($"{Subscription(Clinic.Id)}/payments", new
        {
            amountEgp = 900m,
            paidOn = paidOn.ToString("yyyy-MM-dd"),
            method = "Wallet",
            reference = "W-12",
            note = "دفعة متأخرة",
        });
        Assert.Equal(200, paid.StatusCode);

        var history = await console.GetAsync($"{Subscription(Clinic.Id)}/payments");
        Assert.Equal(200, history.StatusCode);
        var row = Assert.Single(history.Body.EnumerateArray().ToList());
        Assert.Equal(900m, row.GetProperty("amountEgp").GetDecimal());
        Assert.Equal(paidOn, DateOnly.Parse(row.GetProperty("paidOn").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("Wallet", row.GetProperty("method").GetString());
        Assert.Equal("W-12", row.GetProperty("reference").GetString());
        Assert.Equal("دفعة متأخرة", row.GetProperty("note").GetString());
        Assert.Equal(console.User!.Id, row.GetProperty("recordedByUserId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("recordedBy").GetString()));

        // The row is the record of what was taken, and the payment is not editable: the history is the only view of it.
        var stored = await World.WithDbAsync(d => d.ClinicSubscriptionPayments.AsNoTracking()
            .FirstAsync(p => p.SubscriptionId == row.GetProperty("subscriptionId").GetGuid()));
        Assert.Equal(900m, stored.AmountEgp);
        Assert.Equal(console.User!.Id, stored.RecordedByUserId);
    }

    [Fact]
    public async Task A_renewal_date_in_the_past_reads_as_due_and_nothing_suspends_the_clinic()
    {
        var console = await ConsoleAdminAsync();
        var lapsed = LocalToday.AddDays(-1);
        var set = await console.PutAsync(Subscription(Clinic.Id), new
        {
            planName = "Basic",
            amountEgp = 500m,
            period = "Monthly",
            startsOn = lapsed.AddMonths(-1).ToString("yyyy-MM-dd"),
            renewsOn = lapsed.ToString("yyyy-MM-dd"),
        });
        Assert.Equal(200, set.StatusCode);
        Assert.True(set["due"].GetBoolean());

        var due = await console.GetAsync($"{Console}/subscriptions/due");
        Assert.Equal(200, due.StatusCode);
        var row = due.Body.GetProperty("items").EnumerateArray().FirstOrDefault(r => r.GetProperty("clinicId").GetGuid() == Clinic.Id);
        Assert.True(row.ValueKind == JsonValueKind.Object, "the lapsed clinic is not in the due list");
        Assert.Equal(lapsed, DateOnly.Parse(row.GetProperty("renewsOn").GetString()!, System.Globalization.CultureInfo.InvariantCulture));

        // The flag is a reading of the date: nothing here touches the clinic's own row.
        var clinic = await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == Clinic.Id));
        Assert.True(clinic.IsActive);
        var subscription = await World.WithDbAsync(d => d.ClinicSubscriptions.AsNoTracking().FirstAsync(s => s.ClinicId == Clinic.Id));
        Assert.Equal("Active", subscription.Status.ToString());

        // Recording the payment leaves the clinic active too, and clears the flag by moving the renewal forward.
        var paid = await console.PostAsync($"{Subscription(Clinic.Id)}/payments", new { amountEgp = 500m });
        Assert.Equal(200, paid.StatusCode);
        Assert.False(paid["due"].GetBoolean());
        Assert.True((await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == Clinic.Id))).IsActive);
    }

    [Fact]
    public async Task A_cancelled_plan_is_not_due_and_takes_no_payment()
    {
        var console = await ConsoleAdminAsync();
        var lapsed = LocalToday.AddDays(-3);
        Assert.Equal(200, (await console.PutAsync(Subscription(Clinic.Id), new
        {
            planName = "Basic",
            amountEgp = 500m,
            period = "Monthly",
            renewsOn = lapsed.ToString("yyyy-MM-dd"),
        })).StatusCode);
        Assert.Equal(200, (await console.PutAsync(Subscription(Clinic.Id), new { cancelled = true })).StatusCode);

        var due = await console.GetAsync($"{Console}/subscriptions/due");
        Assert.Equal(200, due.StatusCode);
        Assert.DoesNotContain(due.Body.GetProperty("items").EnumerateArray().ToList(), r => r.GetProperty("clinicId").GetGuid() == Clinic.Id);

        var paid = await console.PostAsync($"{Subscription(Clinic.Id)}/payments", new { amountEgp = 500m });
        Assert.Equal(409, paid.StatusCode);
        Assert.Equal("INVALID_TRANSITION", paid.Code);
    }

    [Fact]
    public async Task Only_a_platform_admin_reaches_the_platform_billing()
    {
        // A clinic's own admin has no door here. The console runs on its own scheme, so a clinic token is not refused by
        // role but unauthenticated on this surface: 401 is what every console route answers a clinic session, the same
        // way the console's own tests assert it for a session that is not a console session.
        var refused = await ClinicAdmin.PutAsync(Subscription(Clinic.Id), new { planName = "Basic", amountEgp = 500m, period = "Monthly" });
        Assert.Equal(401, refused.StatusCode);
        Assert.Equal(401, (await ClinicAdmin.GetAsync(Subscription(Clinic.Id))).StatusCode);
        Assert.Equal(401, (await ClinicAdmin.GetAsync($"{Console}/subscriptions/due")).StatusCode);
        Assert.Equal(401, (await ClinicAdmin.PostAsync($"{Subscription(Clinic.Id)}/payments", new { amountEgp = 500m })).StatusCode);
        // And nothing was written by any of those calls.
        Assert.Empty(await World.WithDbAsync(d => d.ClinicSubscriptions.Where(s => s.ClinicId == Clinic.Id).ToListAsync()));
    }

    [Fact]
    public async Task A_plan_is_set_and_corrected_in_place_and_nothing_is_seeded()
    {
        var console = await ConsoleAdminAsync();

        // Nothing is seeded: before the console sets a plan, the clinic has none.
        var empty = await console.GetAsync(Subscription(Clinic.Id));
        Assert.True(empty.StatusCode is 200 or 204, $"an unset plan answered {empty.StatusCode}");
        Assert.True(empty.Body.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined, "an unset plan answered a body");

        Assert.Equal(200, (await console.PutAsync(Subscription(Clinic.Id), new { planName = "Basic", amountEgp = 500m, period = "Monthly" })).StatusCode);
        var corrected = await console.PutAsync(Subscription(Clinic.Id), new { planName = "Pro", amountEgp = 900m });
        Assert.Equal(200, corrected.StatusCode);
        Assert.Equal("Pro", corrected["planName"].GetString());
        Assert.Equal(900m, corrected["amountEgp"].GetDecimal());
        // One row per clinic, corrected in place rather than added again.
        var rows = await World.WithDbAsync(d => d.ClinicSubscriptions.AsNoTracking().Where(s => s.ClinicId == Clinic.Id).ToListAsync());
        Assert.Single(rows);
        Assert.Equal("Pro", rows[0].PlanName);

        // The console's audit trail carries both changes.
        var audit = await World.WithDbAsync(d => d.ConsoleAuditEntries.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Action.StartsWith("clinic-subscription."))
            .OrderBy(a => a.At).ToListAsync());
        Assert.Contains(audit, a => a.Action == "clinic-subscription.created");
        Assert.Contains(audit, a => a.Action == "clinic-subscription.updated");
    }
    // Two payments at once must not both credit the same period: the row is locked while the first one writes, so the
    // second reads the renewal the first one made and the clinic is credited two periods, not one (Claude's review).
    [Fact]
    public async Task Two_payments_at_once_move_the_renewal_two_periods()
    {
        var console = await ConsoleAdminAsync();
        var set = await console.PutAsync(Subscription(Clinic.Id), new
        {
            planName = "Basic",
            amountEgp = 500m,
            period = "Monthly",
            startsOn = "2026-11-01",
            renewsOn = "2026-12-01",
        });
        Assert.Equal(200, set.StatusCode);

        var results = await Task.WhenAll(
            console.PostAsync($"{Subscription(Clinic.Id)}/payments", new { amountEgp = 500m }),
            console.PostAsync($"{Subscription(Clinic.Id)}/payments", new { amountEgp = 500m }));
        Assert.All(results, r => Assert.Equal(200, r.StatusCode));

        // Two months on from the day that was already due, and both payments on the record.
        var after = await console.GetAsync(Subscription(Clinic.Id));
        Assert.Equal(new DateOnly(2027, 2, 1), Day(after.Body, "renewsOn"));
        Assert.Equal(2, after["paymentsCount"].GetInt32());
        Assert.Equal(1000m, after["paidEgp"].GetDecimal());
    }

    // Two first PUTs at once: whichever one loses the unique index is told it lost it - a 409, never a 500 - and the
    // clinic still ends up with one row (Claude's review, Dec 23, 2026). Either request may win, and the loser may also
    // arrive late enough to read the row and correct it, which is why both answers are accepted and only 500 is not.
    [Fact]
    public async Task Two_first_puts_at_once_never_answer_500()
    {
        var console = await ConsoleAdminAsync();
        var body = new { planName = "Basic", amountEgp = 500m, period = "Monthly", startsOn = "2026-11-01", renewsOn = "2026-12-01" };
        var results = await Task.WhenAll(
            console.PutAsync(Subscription(Clinic.Id), body),
            console.PutAsync(Subscription(Clinic.Id), body));

        Assert.All(results, r => Assert.True(r.StatusCode is 200 or 409, $"a first PUT answered {r.StatusCode}"));
        Assert.Contains(results, r => r.StatusCode == 200);
        var refused = results.Where(r => r.StatusCode == 409).ToList();
        Assert.All(refused, r => Assert.Equal("SUBSCRIPTION_EXISTS", r.Code));

        var rows = await World.WithDbAsync(d => d.ClinicSubscriptions.AsNoTracking().Where(s => s.ClinicId == Clinic.Id).ToListAsync());
        Assert.Single(rows);
        Assert.Equal("Basic", rows[0].PlanName);
    }
}
