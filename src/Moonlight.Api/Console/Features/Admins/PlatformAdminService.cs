using System.Net.Mail;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Auth;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Admins;

/// <summary>
/// Who may open the console. A platform admin is an ordinary user row carrying the platform role, a password and an
/// authenticator of its own; nothing here touches a clinic, and no route ever returns a hash or a secret.
/// </summary>
public sealed class PlatformAdminService(MoonlightDbContext db, AuditLog audit, TimeProvider clock)
{
    /// <summary>Longest password accepted, for the reason the sign-in has one: hashing is deliberately slow.</summary>
    public const int MaximumPasswordLength = 128;

    public async Task<PlatformAdminsDto> ListAsync(Guid currentAdminId, CancellationToken ct)
    {
        var admins = await db.Users.AsNoTracking()
            .Where(u => u.Role == UserRole.PlatformAdmin)
            .OrderBy(u => u.CreatedAt)
            .ThenBy(u => u.Email)
            .ToListAsync(ct);

        var ids = admins.Select(a => a.Id).ToList();
        var left = await db.ConsoleRecoveryCodes.AsNoTracking()
            .Where(c => ids.Contains(c.UserId) && c.UsedAt == null)
            .GroupBy(c => c.UserId)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.UserId, x => x.Count, ct);

        return new PlatformAdminsDto(
            admins.Select(a => ToDto(a, left.GetValueOrDefault(a.Id))).ToList(),
            currentAdminId);
    }

    public async Task<PlatformAdminDto> CreateAsync(CreatePlatformAdminRequest request, Guid currentAdminId, CancellationToken ct)
    {
        var email = (request.Email ?? "").Trim().ToLowerInvariant();
        var password = request.Password ?? "";
        new ValidationErrors()
            .Require(IsEmail(email), "email", "Enter a valid email address.")
            .Require(PhoneNumber.TryNormalize(request.Phone, out _), "phone", "Enter a valid Egyptian mobile number, for example 01012345678.")
            .Require(password.Length >= ConsoleOptions.MinimumPasswordLength, "password", $"password must be at least {ConsoleOptions.MinimumPasswordLength} characters.")
            .Require(password.Length <= MaximumPasswordLength, "password", $"password must be at most {MaximumPasswordLength} characters.")
            .ThrowIfAny();

        PhoneNumber.TryNormalize(request.Phone, out var phone);
        if (await db.Users.AnyAsync(u => u.Email == email, ct))
        {
            throw new ApiException(ErrorCodes.EmailTaken);
        }

        // The number is how the account is named inside the platform, and one number is one person: a second account on
        // the same number would make the authenticator's own label ambiguous.
        if (await db.Users.AnyAsync(u => u.Phone == phone, ct))
        {
            throw new ApiException(ErrorCodes.PhoneTaken);
        }

        var admin = new User
        {
            Phone = phone,
            FullName = string.IsNullOrWhiteSpace(request.FullName) ? null : request.FullName.Trim(),
            Role = UserRole.PlatformAdmin,
            Email = email,
            PasswordHash = PasswordHash.Create(password),
            CreatedAt = clock.GetUtcNow().UtcDateTime,
            IsActive = true,
        };
        db.Users.Add(admin);
        audit.Add(await ActorAsync(currentAdminId, ct), "admin.created", null, new { admin.Email, admin.Phone });
        await db.SaveChangesAsync(ct);
        return ToDto(admin, 0);
    }

    public async Task<PlatformAdminDto> SetActiveAsync(Guid id, bool active, Guid currentAdminId, CancellationToken ct)
    {
        var admin = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.Role == UserRole.PlatformAdmin, ct)
            ?? throw ApiException.NotFound();

        if (!active)
        {
            // Two ways to shut the console for good: locking yourself out, and locking out the last account that can open
            // it. Deactivating an admin ends their console sessions with them: a session needs an active account.
            var activeAdmins = await db.Users.CountAsync(u => u.Role == UserRole.PlatformAdmin && u.IsActive, ct);
            if (admin.Id == currentAdminId || (admin.IsActive && activeAdmins <= 1))
            {
                throw new ApiException(ErrorCodes.LastAdmin);
            }
        }

        admin.IsActive = active;
        audit.Add(await ActorAsync(currentAdminId, ct), active ? "admin.activated" : "admin.deactivated", null, new { admin.Email });
        await db.SaveChangesAsync(ct);
        return ToDto(admin, await db.ConsoleRecoveryCodes.CountAsync(c => c.UserId == admin.Id && c.UsedAt == null, ct));
    }

    /// <summary>The signed-in admin's own account, which is what the security screen is about.</summary>
    public async Task<PlatformAdminDto> SelfAsync(Guid adminId, CancellationToken ct)
    {
        var admin = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == adminId && u.Role == UserRole.PlatformAdmin, ct)
            ?? throw new ApiException(ErrorCodes.Unauthorized);
        return ToDto(admin, await db.ConsoleRecoveryCodes.CountAsync(c => c.UserId == adminId && c.UsedAt == null, ct));
    }

    private async Task<string> ActorAsync(Guid adminId, CancellationToken ct)
    {
        var email = await db.Users.AsNoTracking().Where(u => u.Id == adminId).Select(u => u.Email).FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(email) ? adminId.ToString() : email;
    }

    private static PlatformAdminDto ToDto(User admin, int recoveryCodesLeft) =>
        new(admin.Id, admin.Email, admin.Phone, admin.FullName, admin.IsActive, admin.CreatedAt, admin.TotpEnabledAt, recoveryCodesLeft);

    private static bool IsEmail(string value) =>
        value.Length is > 3 and <= 254
        && MailAddress.TryCreate(value, out var address)
        && address.Address == value
        && value.Contains('.', StringComparison.Ordinal);
}
