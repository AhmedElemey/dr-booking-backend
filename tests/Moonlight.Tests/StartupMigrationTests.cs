using Microsoft.EntityFrameworkCore;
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
