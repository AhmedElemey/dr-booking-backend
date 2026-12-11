using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Infrastructure;

using Npgsql;

namespace Moonlight.Api.Features.Me;

public sealed record UpdateMeDto(string? FullName, string? PreferredLanguage, bool? WhatsAppOptIn = null, bool? MarketingOptIn = null);

public sealed record DeviceTokenDto(string? Token, DevicePlatform? Platform);

public sealed record DeviceTokenIdDto(Guid Id);

[ApiController]
[Route("api/v1/me")]
[Authorize]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
public class MeController(MoonlightDbContext db, CurrentUser current, TimeProvider clock, IOptions<NotificationsOptions> notifications, CouponService coupons) : ControllerBase
{
    /// <summary>The current user, with doctorId / clinicId for doctors and staff.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(UserDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
    public async Task<UserDto> Get(CancellationToken ct) => await db.ToDtoAsync(await LoadUserAsync(ct), ct);

    /// <summary>Update the caller's full name, preferred language (ar|en) and the WhatsApp / marketing opt-ins (both default to true).</summary>
    [HttpPut]
    [ProducesResponseType(typeof(UserDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
    public async Task<UserDto> Update(UpdateMeDto request, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        if (request.FullName is not null)
        {
            errors.RequireText(request.FullName, "fullName", 200);
        }

        if (request.PreferredLanguage is not null)
        {
            errors.Require(request.PreferredLanguage is "ar" or "en", "preferredLanguage", "preferredLanguage must be 'ar' or 'en'.");
        }

        errors.ThrowIfAny();

        var user = await LoadUserAsync(ct);
        user.FullName = request.FullName?.Trim() ?? user.FullName;
        user.PreferredLanguage = request.PreferredLanguage ?? user.PreferredLanguage;
        user.WhatsAppOptIn = request.WhatsAppOptIn ?? user.WhatsAppOptIn;
        user.MarketingOptIn = request.MarketingOptIn ?? user.MarketingOptIn;
        await db.SaveChangesAsync(ct);
        return await db.ToDtoAsync(user, ct);
    }

    /// <summary>Delete a patient account and its sessions. Eligible booking history stays at the clinic under an anonymous reference.</summary>
    [HttpDelete]
    [Authorize(Roles = Roles.Patient)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteAccount(CancellationToken ct)
    {
        var id = current.Id;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            // Lock the account before checking for history so a concurrent booking/record write cannot attach to it
            // between the check and the delete. The restricted foreign keys are a second line of defence.
            var locked = await db.Users.FromSql($"SELECT * FROM users WHERE id = {id} FOR UPDATE").ToListAsync(ct);
            var user = locked.SingleOrDefault();
            if (user is null || !user.IsActive || user.Role != UserRole.Patient)
            {
                throw new ApiException(ErrorCodes.Unauthorized);
            }

            if (await db.PatientMedicalInfos.AnyAsync(m => m.PatientUserId == id, ct)
                || await db.PatientRecordEntries.IgnoreQueryFilters().AnyAsync(r => r.PatientUserId == id || r.AuthorUserId == id, ct)
                || await db.ToothEntries.IgnoreQueryFilters().AnyAsync(r => r.PatientUserId == id || r.AuthorUserId == id, ct)
                || await db.MedicalRecordAccesses.IgnoreQueryFilters().AnyAsync(a => a.PatientUserId == id || a.ActorUserId == id, ct)
                || await db.OutboundMessages.IgnoreQueryFilters().AnyAsync(m => m.UserId == id || m.To == user.Phone, ct)
                || await db.RecallSends.AnyAsync(r => r.PatientUserId == id, ct)
                || await db.Memberships.AnyAsync(m => m.UserId == id, ct))
            {
                throw new ApiException(ErrorCodes.AccountDeleteRequiresSupport);
            }

            await DeletedPatientHistory.DetachAsync(db, coupons, id, clock.GetUtcNow().UtcDateTime, ct);
            await db.OtpCodes.Where(o => o.Phone == user.Phone).ExecuteDeleteAsync(ct);
            db.Users.Remove(user); // Cascades to refresh tokens, devices, family profiles and waiting-list entries.
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return NoContent();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            // Retain any dependent clinical or financial row not anticipated by the preflight checks.
            throw new ApiException(ErrorCodes.AccountDeleteRequiresSupport);
        }
        catch (Exception ex) when (ex.IsRetryableConflict())
        {
            throw new ApiException(ErrorCodes.AccountDeleteRetry);
        }
    }

    /// <summary>
    /// Register (or re-assign) an FCM device token for push notifications. Idempotent by token. An account keeps at most
    /// Notifications:MaxDevicesPerAccount devices; registering one more drops the oldest, so an old phone stops receiving.
    /// </summary>
    [HttpPut("device-tokens")]
    [Authorize(Roles = Roles.Patient)]
    [ProducesResponseType(typeof(DeviceTokenIdDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    public async Task<DeviceTokenIdDto> RegisterDeviceToken(DeviceTokenDto request, CancellationToken ct)
    {
        new ValidationErrors()
            .RequireText(request.Token, "token", 512)
            .Require(request.Platform is not null, "platform", "platform must be 'ios' or 'android'.")
            .ThrowIfAny();

        var token = request.Token!.Trim();
        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.DeviceTokens.FirstOrDefaultAsync(t => t.FcmToken == token, ct);
        if (existing is null)
        {
            existing = new DeviceToken { FcmToken = token, CreatedAt = now, LastSeenAt = now };
            db.DeviceTokens.Add(existing);
        }

        existing.UserId = current.Id;
        existing.Platform = request.Platform!.Value;
        // Registering again is this device saying it is still here; the app does it every time it opens.
        existing.LastSeenAt = now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Concurrent registration of the same token: the other request won, which is the same outcome.
            db.Entry(existing).State = EntityState.Detached;
            existing = await db.DeviceTokens.FirstAsync(t => t.FcmToken == token, ct);
        }

        await DropStaleDevicesAsync(ct);

        return new DeviceTokenIdDto(existing.Id);
    }

    /// <summary>Unregister a device token (on logout).</summary>
    [HttpDelete("device-tokens/{id:guid}")]
    [Authorize(Roles = Roles.Patient)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteDeviceToken(Guid id, CancellationToken ct)
    {
        var userId = current.Id;
        var deleted = await db.DeviceTokens.Where(t => t.Id == id && t.UserId == userId).ExecuteDeleteAsync(ct);
        return deleted == 0 ? throw ApiException.NotFound() : NoContent();
    }

    // The cap is per account, not per token, and "stale" means silent the longest: a phone that registers again is in
    // use, however long ago it first appeared, so LastSeenAt decides and CreatedAt only breaks a tie.
    private async Task DropStaleDevicesAsync(CancellationToken ct)
    {
        var cap = Math.Max(1, notifications.Value.MaxDevicesPerAccount);
        var userId = current.Id;
        var tokens = await db.DeviceTokens.Where(t => t.UserId == userId)
            .OrderByDescending(t => t.LastSeenAt).ThenByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id)
            .Select(t => t.Id)
            .ToListAsync(ct);
        if (tokens.Count <= cap)
        {
            return;
        }

        var stale = tokens.Skip(cap).ToList();
        await db.DeviceTokens.Where(t => stale.Contains(t.Id)).ExecuteDeleteAsync(ct);
    }

    private async Task<User> LoadUserAsync(CancellationToken ct)
    {
        var userId = current.Id;
        return await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct) ?? throw new ApiException(ErrorCodes.Unauthorized);
    }
}
