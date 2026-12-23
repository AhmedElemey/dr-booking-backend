using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Console.Domain;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Subscriptions;

/// <summary>
/// The daily check behind F12.2 (Dec 22, 2026): it marks the subscriptions whose renewal day has arrived in their clinic's
/// own timezone, once for that renewal day. It is the only thing that writes the mark, it is idempotent, and it does
/// nothing else: no suspension, no status change, no message to a clinic, no switch. A clinic that never pays keeps
/// working exactly as it did; the platform sees it on the due list.
/// </summary>
public sealed class SubscriptionDueProcessor(MoonlightDbContext db, TimeProvider clock)
{
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        // The platform's own table: every clinic's subscription, read across clinics on purpose, like the console reads it.
        var rows = await db.ClinicSubscriptions
            .Include(s => s.Clinic)
            .Where(s => s.Status == SubscriptionStatus.Active)
            .ToListAsync(ct);

        var flagged = 0;
        foreach (var subscription in rows)
        {
            if (subscription.Clinic is not { } clinic)
            {
                continue;
            }

            // The clinic's own day: a renewal due on the 1st is due from midnight in Cairo, not in the server's zone.
            var today = ClinicTime.LocalDate(now, ClinicTime.FindZone(clinic.Timezone));
            if (subscription.RenewsOn > today || subscription.DueFlaggedOn == subscription.RenewsOn)
            {
                continue;
            }

            subscription.DueFlaggedOn = subscription.RenewsOn;
            subscription.DueFlaggedAt = now;
            flagged++;
        }

        if (flagged > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return flagged;
    }
}

/// <summary>
/// Runs the due check once when the host starts and then once a day. It shares the jobs' on/off switch (Jobs:Enabled), so a
/// deployment that turns the background work off runs none of it.
/// </summary>
public sealed class SubscriptionDueBackgroundService(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<SubscriptionDueBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                // Every clinic's subscription comes due on its own clock, so the check reads across clinics.
                scope.ServiceProvider.GetRequiredService<ClinicScope>().CrossClinic();
                await scope.ServiceProvider.GetRequiredService<SubscriptionDueProcessor>().RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The subscription due check failed; it will run again on the next tick.");
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
