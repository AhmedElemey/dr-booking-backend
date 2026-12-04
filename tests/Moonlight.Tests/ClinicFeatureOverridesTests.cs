using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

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
        return services.BuildServiceProvider();
    }

    private static async Task<Guid> NewClinicWithOverrideAsync(MoonlightDbContext context, string key, bool enabled)
    {
        var clinic = new Clinic
        {
            NameAr = "ar",
            NameEn = "Overrides " + Guid.NewGuid().ToString("N"),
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

    [Fact]
    public async Task The_host_loads_the_overrides_before_the_first_request_and_runs_the_refresher()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);

        var overrides = factory.Services.GetRequiredService<ClinicFeatureOverrides>();

        Assert.True(overrides.IsLoaded);
        Assert.Contains(factory.Services.GetServices<IHostedService>(), s => s is ClinicFeatureOverridesRefresher);
    }
}
