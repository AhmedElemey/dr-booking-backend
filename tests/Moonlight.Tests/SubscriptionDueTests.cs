using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Moonlight.Api.Console.Domain;
using Moonlight.Api.Console.Features.Subscriptions;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The daily check behind F12.2 (Dec 22, 2026): it marks a subscription whose renewal day has arrived, once for that day.
// It is the only writer of the mark, it is idempotent, and it does nothing else - no suspension, no status change, no
// message, no switch. A clinic that never pays keeps working exactly as it did.
public class SubscriptionDueTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Console = "/api/v1/console";

    private async Task<Session> ConsoleAdminAsync() => await World.ConsoleSessionAsync((await World.NewAdminAsync()).Phone);

    private static string Subscription(Guid clinicId) => $"{Console}/clinics/{clinicId}/subscription";

    private DateOnly LocalToday => ClinicTime.LocalDate(Factory.Clock.UtcNow, Cairo);

    // One run of the check, in its own scope and across clinics, the way the background service runs it.
    private async Task<int> RunCheckAsync()
    {
        using var scope = Factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ClinicScope>().CrossClinic();
        return await scope.ServiceProvider.GetRequiredService<SubscriptionDueProcessor>().RunOnceAsync(CancellationToken.None);
    }

    private Task<ClinicSubscription> StoredAsync() =>
        World.WithDbAsync(d => d.ClinicSubscriptions.AsNoTracking().FirstAsync(s => s.ClinicId == Clinic.Id));

    private async Task SetAsync(Session console, DateOnly renewsOn, bool cancelled = false)
    {
        var response = await console.PutAsync(Subscription(Clinic.Id), new
        {
            planName = "Basic",
            amountEgp = 500m,
            period = "Monthly",
            startsOn = renewsOn.AddMonths(-1).ToString("yyyy-MM-dd"),
            renewsOn = renewsOn.ToString("yyyy-MM-dd"),
            cancelled,
        });
        Assert.Equal(200, response.StatusCode);
    }

    [Fact]
    public async Task A_due_renewal_is_flagged_once_and_a_second_run_changes_nothing()
    {
        var console = await ConsoleAdminAsync();
        var due = LocalToday.AddDays(-2);
        await SetAsync(console, due);

        var firstRun = await RunCheckAsync();
        Assert.True(firstRun >= 1, $"the check flagged {firstRun} subscriptions");
        var flagged = await StoredAsync();
        Assert.Equal(due, flagged.DueFlaggedOn);
        Assert.NotNull(flagged.DueFlaggedAt);

        // Idempotent: a second run inside the same day leaves this row's mark exactly as it was.
        var markedAt = flagged.DueFlaggedAt;
        await RunCheckAsync();
        var again = await StoredAsync();
        Assert.Equal(due, again.DueFlaggedOn);
        Assert.Equal(markedAt, again.DueFlaggedAt);

        // The console shows the mark next to the renewal it was for.
        var read = await console.GetAsync(Subscription(Clinic.Id));
        Assert.Equal(200, read.StatusCode);
        Assert.True(read["due"].GetBoolean());
        Assert.Equal(due, DateOnly.Parse(read["dueFlaggedOn"].GetString()!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_renewal_in_the_future_is_not_flagged()
    {
        var console = await ConsoleAdminAsync();
        await SetAsync(console, LocalToday.AddDays(5));

        await RunCheckAsync();
        Assert.Null((await StoredAsync()).DueFlaggedOn);

        var read = await console.GetAsync(Subscription(Clinic.Id));
        Assert.False(read["due"].GetBoolean());
        Assert.Equal(JsonValueKind.Null, read.Body.GetProperty("dueFlaggedOn").ValueKind);
    }

    [Fact]
    public async Task A_cancelled_plan_is_not_flagged()
    {
        var console = await ConsoleAdminAsync();
        await SetAsync(console, LocalToday.AddDays(-3), cancelled: true);

        await RunCheckAsync();
        Assert.Null((await StoredAsync()).DueFlaggedOn);
    }

    [Fact]
    public async Task Recording_a_payment_clears_the_mark_and_the_next_run_leaves_it_clear()
    {
        var console = await ConsoleAdminAsync();
        var due = LocalToday.AddDays(-1);
        await SetAsync(console, due);
        Assert.True(await RunCheckAsync() >= 1);

        var paid = await console.PostAsync($"{Subscription(Clinic.Id)}/payments", new { amountEgp = 500m });
        Assert.Equal(200, paid.StatusCode);

        // The renewal moved a month on, so the mark that belonged to the old day is gone and the answer carries none.
        var afterPayment = await StoredAsync();
        Assert.Null(afterPayment.DueFlaggedOn);
        Assert.Null(afterPayment.DueFlaggedAt);
        Assert.Equal(due.AddMonths(1), afterPayment.RenewsOn);
        Assert.Equal(JsonValueKind.Null, paid.Body.GetProperty("dueFlaggedOn").ValueKind);
        Assert.False(paid["due"].GetBoolean());

        await RunCheckAsync();
        Assert.Null((await StoredAsync()).DueFlaggedOn);
    }

    [Fact]
    public async Task The_check_never_touches_the_clinic_or_the_subscription_status()
    {
        var console = await ConsoleAdminAsync();
        await SetAsync(console, LocalToday.AddDays(-10));
        Assert.True(await RunCheckAsync() >= 1);
        await RunCheckAsync();

        var clinic = await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == Clinic.Id));
        Assert.True(clinic.IsActive);
        var subscription = await StoredAsync();
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
    }

    // The job only exists if the host starts it: the class being in the assembly and registered as a scoped service is
    // not the same thing, and the first version of this feature shipped with exactly that gap (Claude's review, Dec 23, 2026).
    [Fact]
    public async Task The_host_starts_the_daily_check()
    {
        // The test host runs with jobs off, so this asks a host of its own that has them on: the question is whether the
        // application registers the check at all, which is exactly what #312 shipped without.
        await using var factory = new MoonlightApiFactory(ConnectionString, settings: new Dictionary<string, string?> { ["Jobs:Enabled"] = "true" });
        Assert.Contains(factory.Services.GetServices<IHostedService>(), s => s is SubscriptionDueBackgroundService);
    }
}
