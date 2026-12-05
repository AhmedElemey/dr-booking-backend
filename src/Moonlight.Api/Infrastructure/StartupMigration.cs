using Microsoft.EntityFrameworkCore;

namespace Moonlight.Api.Infrastructure;

// Applies the EF migrations at startup when Database:MigrateOnStartup is on. The switch stands on its own: it is not
// tied to the environment and not tied to demo seeding, so a deployed instance can bring its own schema up to date
// without turning on synthetic data.
//
// More than one instance can start at the same moment, so on Postgres the runner takes a session-level advisory lock
// first. The second instance blocks until the first has finished, then finds nothing left to apply and starts serving.
// The lock is released on the same connection, and a crashed instance releases it when its session ends.
public static class StartupMigration
{
    // The configuration key, as it arrives from the environment: Database__MigrateOnStartup.
    public const string FlagKey = "Database:MigrateOnStartup";

    // ASCII "moonligh", fixed for good. Two versions of the app starting together must queue on the same key, so this
    // value is part of the contract and never changes.
    public const long AdvisoryLockKey = 0x6D6F6F6E6C696768;

    // Returns the migrations this run applied, in order. Empty when the schema was already current.
    public static async Task<IReadOnlyList<string>> RunAsync(
        MoonlightDbContext db,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsNpgsql())
        {
            return await MigrateAsync(db, logger, cancellationToken);
        }

        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock({AdvisoryLockKey})", cancellationToken);
            try
            {
                return await MigrateAsync(db, logger, cancellationToken);
            }
            finally
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({AdvisoryLockKey})", cancellationToken);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<IReadOnlyList<string>> MigrateAsync(
        MoonlightDbContext db,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        if (pending.Count == 0)
        {
            logger.LogInformation("Database schema is current; no migrations to apply.");
            return pending;
        }

        logger.LogInformation(
            "Applying {Count} database migration(s): {Migrations}",
            pending.Count,
            string.Join(", ", pending));
        await db.Database.MigrateAsync(cancellationToken);
        logger.LogInformation("Applied {Count} database migration(s).", pending.Count);
        return pending;
    }
}
