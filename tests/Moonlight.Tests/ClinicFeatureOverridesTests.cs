using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The clinic feature overrides are loaded when the host starts and refreshed in the background: a request that asks for a
// switch reads memory and never opens a database scope, takes a lock or blocks a thread.
public sealed class ClinicFeatureOverridesTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    // Counts how many scopes (and so how many DbContexts and connections) the cache asked for.
    private sealed class CountingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public int Created;

        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref Created);
            return inner.CreateScope();
        }
    }

    private ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddDbContext<MoonlightDbContext>(o => o.UseNpgsql(db.ConnectionString).UseSnakeCaseNamingConvention());
        // The same clinic scope the host registers: the refresh reads every clinic on purpose.
        services.AddScoped<ClinicScope>();
        return services.BuildServiceProvider();
    }

    private static async Task<Guid> NewClinicWithOverrideAsync(MoonlightDbContext context, string key, bool enabled)
    {
        var clinic = new Clinic
        {
            NameAr = "ar",
            NameEn = "Overrides " + Guid.NewGuid().ToString("N"),
            Slug = "overrides-" + Guid.NewGuid().ToString("N")[..8],
            Region = "Cairo",
            AddressAr = "عنوان",
            AddressEn = "Address",
            City = "Cairo",
            Phone = "+20221234567",
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
        };
        context.Clinics.Add(clinic);
        context.ClinicFeatureOverrides.Add(new ClinicFeatureOverride { ClinicId = clinic.Id, Key = key, Enabled = enabled, UpdatedAt = DateTime.UtcNow });
        await context.SaveChangesAsync();
        return clinic.Id;
    }

    [Fact]
    public async Task Reading_a_switch_never_opens_a_database_scope_after_the_load()
    {
        await using var provider = Provider();
        Guid clinicId;
        await using (var scope = provider.CreateAsyncScope())
        {
            clinicId = await NewClinicWithOverrideAsync(scope.ServiceProvider.GetRequiredService<MoonlightDbContext>(), FeatureKeys.Reviews, true);
        }

        var scopes = new CountingScopeFactory(provider.GetRequiredService<IServiceScopeFactory>());
        var overrides = new ClinicFeatureOverrides(scopes);
        Assert.False(overrides.IsLoaded);

        await overrides.RefreshAsync();

        Assert.True(overrides.IsLoaded);
        Assert.Equal(1, scopes.Created);
        for (var i = 0; i < 1000; i++)
        {
            Assert.True(overrides.Get(clinicId, FeatureKeys.Reviews));
            Assert.Null(overrides.Get(clinicId, FeatureKeys.Reports));
            _ = overrides.SoleClinicId;
        }

        Assert.Equal(1, scopes.Created);
    }

    [Fact]
    public async Task An_old_override_of_a_platform_key_is_ignored()
    {
        await using var provider = Provider();
        Guid clinicId;
        await using (var scope = provider.CreateAsyncScope())
        {
            clinicId = await NewClinicWithOverrideAsync(scope.ServiceProvider.GetRequiredService<MoonlightDbContext>(), FeatureKeys.FamilyAccounts, false);
        }

        var overrides = new ClinicFeatureOverrides(provider.GetRequiredService<IServiceScopeFactory>());
        await overrides.RefreshAsync();

        Assert.Null(overrides.Get(clinicId, FeatureKeys.FamilyAccounts));
    }

    [Fact]
    public async Task A_refresh_picks_up_a_change_made_by_someone_else()
    {
        await using var provider = Provider();
        var overrides = new ClinicFeatureOverrides(provider.GetRequiredService<IServiceScopeFactory>());
        await overrides.RefreshAsync();

        Guid clinicId;
        await using (var scope = provider.CreateAsyncScope())
        {
            clinicId = await NewClinicWithOverrideAsync(scope.ServiceProvider.GetRequiredService<MoonlightDbContext>(), FeatureKeys.Promotions, false);
        }

        // Another instance wrote it: this copy does not know until the next refresh.
        Assert.Null(overrides.Get(clinicId, FeatureKeys.Promotions));
        await overrides.RefreshAsync();
        Assert.False(overrides.Get(clinicId, FeatureKeys.Promotions));
    }

    [Fact]
    public async Task A_local_write_is_visible_at_once()
    {
        await using var provider = Provider();
        var overrides = new ClinicFeatureOverrides(provider.GetRequiredService<IServiceScopeFactory>());
        var clinicId = Guid.NewGuid();

        overrides.SetLocal(clinicId, new Dictionary<string, bool> { [FeatureKeys.LiveQueue] = true });

        Assert.True(overrides.Get(clinicId, FeatureKeys.LiveQueue));
    }

    // Fails every scope request while Broken is set, like a database that went away.
    private sealed class FlakyScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public bool Broken;
        public int Failures;
        public int Calls;

        // Fails the next Failures calls (a database that is still waking up), or every call while Broken is set.
        public IServiceScope CreateScope()
        {
            Calls++;
            if (Broken || Failures-- > 0)
            {
                throw new InvalidOperationException("database unreachable");
            }

            return inner.CreateScope();
        }
    }

    private static ClinicFeatureOverridesRefresher Refresher(ClinicFeatureOverrides overrides) =>
        new(overrides, Microsoft.Extensions.Logging.Abstractions.NullLogger<ClinicFeatureOverridesRefresher>.Instance, TimeSpan.FromMilliseconds(1));

    [Fact]
    public async Task The_host_does_not_start_when_all_five_first_loads_fail()
    {
        await using var provider = Provider();
        var scopes = new FlakyScopeFactory(provider.GetRequiredService<IServiceScopeFactory>()) { Broken = true };
        var refresher = Refresher(new ClinicFeatureOverrides(scopes));

        await Assert.ThrowsAsync<InvalidOperationException>(() => refresher.StartAsync(CancellationToken.None));
        Assert.Equal(5, scopes.Calls);
    }

    [Fact]
    public async Task A_database_that_wakes_up_within_the_five_attempts_is_not_a_failure()
    {
        await using var provider = Provider();
        var scopes = new FlakyScopeFactory(provider.GetRequiredService<IServiceScopeFactory>()) { Failures = 4 };
        var overrides = new ClinicFeatureOverrides(scopes);
        var refresher = Refresher(overrides);

        await refresher.StartAsync(CancellationToken.None);

        Assert.True(overrides.IsLoaded);
        Assert.Equal(5, scopes.Calls);
        await refresher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_failed_refresh_after_a_good_load_keeps_the_last_good_values()
    {
        await using var provider = Provider();
        Guid clinicId;
        await using (var scope = provider.CreateAsyncScope())
        {
            clinicId = await NewClinicWithOverrideAsync(scope.ServiceProvider.GetRequiredService<MoonlightDbContext>(), FeatureKeys.Reports, true);
        }

        var scopes = new FlakyScopeFactory(provider.GetRequiredService<IServiceScopeFactory>());
        var overrides = new ClinicFeatureOverrides(scopes);
        var refresher = Refresher(overrides);
        await refresher.StartAsync(CancellationToken.None);
        Assert.True(overrides.Get(clinicId, FeatureKeys.Reports));

        scopes.Broken = true;
        await refresher.RefreshQuietlyAsync(CancellationToken.None);

        Assert.True(overrides.IsLoaded);
        Assert.True(overrides.Get(clinicId, FeatureKeys.Reports));
        await refresher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_host_loads_the_overrides_before_the_first_request_and_runs_the_refresher()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);

        var overrides = factory.Services.GetRequiredService<ClinicFeatureOverrides>();

        Assert.True(overrides.IsLoaded);
        Assert.Contains(factory.Services.GetServices<IHostedService>(), s => s is ClinicFeatureOverridesRefresher);
    }
}
