using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Auth;

/// <summary>
/// The console's first account, in every environment and not only where demo data is seeded: a platform admin with the
/// email and password from SuperAdmin:Email and SuperAdmin:Password. It fills an account that has no password yet and
/// never touches one that has, so a password changed in the console survives every restart. A lost password is reset by
/// clearing it in the database and setting the two values again (see README, "The console's first account").
/// </summary>
public static class ConsoleBootstrap
{
    public const string EmailKey = "SuperAdmin:Email";
    public const string PasswordKey = "SuperAdmin:Password";
    public const string PhoneKey = "SuperAdmin:Phone";

    public static Task EnsureAsync(
        MoonlightDbContext db,
        IConfiguration configuration,
        TimeProvider clock,
        ILogger logger,
        CancellationToken ct = default) =>
        EnsureAsync(db, configuration[EmailKey], configuration[PasswordKey], configuration[PhoneKey], clock, logger, ct);

    public static async Task EnsureAsync(
        MoonlightDbContext db,
        string? email,
        string? password,
        string? phone,
        TimeProvider clock,
        ILogger logger,
        CancellationToken ct = default)
    {
        var address = (email ?? "").Trim().ToLowerInvariant();
        if (address.Length == 0 || string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning(
                "No SuperAdmin:Email and SuperAdmin:Password are configured: the console has no account that can sign in until they are set.");
            return;
        }

        if (password.Length < ConsoleOptions.MinimumPasswordLength)
        {
            logger.LogError(
                "SuperAdmin:Password is shorter than {Length} characters, so the console account was not seeded. Set a longer one and restart.",
                ConsoleOptions.MinimumPasswordLength);
            return;
        }

        // One password anywhere means the console has its door: seeding again would overwrite what an admin chose.
        if (await db.Users.AnyAsync(u => u.Role == UserRole.PlatformAdmin && u.PasswordHash != null, ct))
        {
            return;
        }

        var admin = await db.Users.FirstOrDefaultAsync(u => u.Role == UserRole.PlatformAdmin && u.Email == address, ct)
            ?? await db.Users.Where(u => u.Role == UserRole.PlatformAdmin).OrderBy(u => u.CreatedAt).ThenBy(u => u.Id)
                .FirstOrDefaultAsync(ct);
        if (admin is null)
        {
            // A new account needs a phone: it is the account's identity everywhere else in the product.
            if (!PhoneNumber.TryNormalize(phone, out var normalized))
            {
                logger.LogError(
                    "There is no platform admin yet and SuperAdmin:Phone is not a valid Egyptian mobile number: set it so the console's first account can be created.");
                return;
            }

            if (await db.Users.AnyAsync(u => u.Phone == normalized, ct))
            {
                logger.LogError(
                    "SuperAdmin:Phone belongs to an account that is not a platform admin: the console's first account was not created.");
                return;
            }

            admin = new User
            {
                Phone = normalized,
                FullName = "Platform admin",
                Role = UserRole.PlatformAdmin,
                IsActive = true,
                CreatedAt = clock.GetUtcNow().UtcDateTime,
            };
            db.Users.Add(admin);
        }

        if (await db.Users.AnyAsync(u => u.Email == address && u.Id != admin.Id, ct))
        {
            logger.LogError("SuperAdmin:Email is already used by another account: the console's first account was not seeded.");
            return;
        }

        admin.Email = address;
        admin.PasswordHash = PasswordHash.Create(password);
        admin.PasswordFailedAttempts = 0;
        admin.PasswordLockedUntil = null;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("The console's super admin is {Email}.", address);
    }
}
