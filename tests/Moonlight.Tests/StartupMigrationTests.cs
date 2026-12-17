using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

using Moonlight.Api.Infrastructure;

using Npgsql;

namespace Moonlight.Tests;

// Database:MigrateOnStartup is the switch that lets a deployed instance bring its own schema up to date, with demo
// seeding off. These tests drive the runner against throwaway databases, so they watch the schema appear, watch a
// second run find nothing, and watch two instances that start together queue on the advisory lock.
public sealed class StartupMigrationTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task AppliesEveryMigrationToAnEmptyDatabase()
    {
        var connectionString = await NewDatabaseAsync();
        try
        {
            await using var context = Context(connectionString);
            var expected = context.Database.GetMigrations().ToList();
            Assert.NotEmpty(expected);
            Assert.Empty(await context.Database.GetAppliedMigrationsAsync());

            var applied = await StartupMigration.RunAsync(context, NullLogger.Instance);

            Assert.Equal(expected, applied);
            Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        }
        finally
        {
            await DropAsync(connectionString);
        }
    }

    [Fact]
    public async Task ASchemaThatIsAlreadyCurrentAppliesNothing()
    {
        var connectionString = await NewDatabaseAsync();
        try
        {
            await using var context = Context(connectionString);
            await StartupMigration.RunAsync(context, NullLogger.Instance);

            var second = await StartupMigration.RunAsync(context, NullLogger.Instance);

            Assert.Empty(second);
            Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        }
        finally
        {
            await DropAsync(connectionString);
        }
    }

    [Fact]
    public async Task TwoInstancesStartingTogetherQueueOnTheLockAndApplyEachMigrationOnce()
    {
        var connectionString = await NewDatabaseAsync();
        try
        {
            await using var first = Context(connectionString);
            await using var second = Context(connectionString);
            var expected = first.Database.GetMigrations().Count();

            var runs = await Task.WhenAll(
                StartupMigration.RunAsync(first, NullLogger.Instance),
                StartupMigration.RunAsync(second, NullLogger.Instance));

            // One instance holds the lock and applies everything; the other waits, then finds the schema current.
            Assert.True(
                runs[0].Count == 0 || runs[1].Count == 0,
                $"both instances migrated: {runs[0].Count} and {runs[1].Count}");
            Assert.Equal(expected, runs[0].Count + runs[1].Count);

            var applied = (await first.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.Equal(expected, applied.Count);
            Assert.Equal(expected, applied.Distinct().Count());
        }
        finally
        {
            await DropAsync(connectionString);
        }
    }

    [Fact]
    public async Task AHostStartedWithTheFlagOnServesWithTheSchemaInPlace()
    {
        await using var factory = new MoonlightApiFactory(
            db.ConnectionString,
            settings: new Dictionary<string, string?> { [StartupMigration.FlagKey] = "true" });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        await using var context = Context(db.ConnectionString);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    // The platform's coupons own their codes through a unique index over the rows that have no clinic. Those rows exist
    // before this migration as the old "not offered to anyone" coupons, so the migration has to clear the way for the
    // index instead of failing on the data the deployed database already holds.
    [Fact]
    public async Task CouponsWithNoClinicFromBeforeAreSwitchedOffAndTheirCodesMadeUnique()
    {
        var connectionString = await NewDatabaseAsync();
        try
        {
            await using var context = Context(connectionString);
            // Up to the migration just before the platform coupons, so the rows can be written in the old shape.
            await context.Database.GetService<IMigrator>().MigrateAsync("20261217014801_AddHomeOfferDecisionNote");

            await using (var seed = new NpgsqlConnection(connectionString))
            {
                await seed.OpenAsync();
                // Two clinic-less coupons sharing a code, which the old rule allowed.
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO coupons (id, code, title_ar, title_en, discount_type, value, valid_from, valid_to,
                                         per_patient_limit, is_public, is_active, redemptions_count, created_at)
                    VALUES (gen_random_uuid(), 'LEGACY', 'قديم', 'Old', 'Percent', 10, current_date, current_date + 30,
                            1, true, true, 0, now() - interval '2 days'),
                           (gen_random_uuid(), 'LEGACY', 'قديم', 'Old', 'Percent', 10, current_date, current_date + 30,
                            1, true, true, 0, now() - interval '1 day');
                    """,
                    seed);
                await insert.ExecuteNonQueryAsync();
            }

            // This is the run that has to get past the unique index.
            var applied = await StartupMigration.RunAsync(context, NullLogger.Instance);
            Assert.Contains("20261217033331_PlatformCouponFundingAndScope", applied);

            await using var read = new NpgsqlConnection(connectionString);
            await read.OpenAsync();
            await using var rows = new NpgsqlCommand(
                "SELECT code, is_active FROM coupons WHERE clinic_id IS NULL ORDER BY created_at", read);
            await using var reader = await rows.ExecuteReaderAsync();
            var found = new List<(string Code, bool Active)>();
            while (await reader.ReadAsync())
            {
                found.Add((reader.GetString(0), reader.GetBoolean(1)));
            }

            Assert.Equal(2, found.Count);
            // Neither is a campaign the platform is running, and the codes no longer collide.
            Assert.All(found, row => Assert.False(row.Active));
            Assert.Equal(2, found.Select(row => row.Code).Distinct().Count());
            Assert.Equal("LEGACY", found[0].Code);
            Assert.StartsWith("LEGACY-", found[1].Code);
        }
        finally
        {
            await DropAsync(connectionString);
        }
    }

    private MoonlightDbContext Context(string connectionString) =>
        new(new DbContextOptionsBuilder<MoonlightDbContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .Options);

    private async Task<string> NewDatabaseAsync()
    {
        var name = "moonlight_migrate_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(db.ConnectionString) { Database = name }.ConnectionString;
    }

    private async Task DropAsync(string connectionString)
    {
        var name = new NpgsqlConnectionStringBuilder(connectionString).Database;
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(AdminConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    private string AdminConnectionString =>
        new NpgsqlConnectionStringBuilder(db.ConnectionString) { Database = "postgres", MaxPoolSize = 2 }.ConnectionString;
}
