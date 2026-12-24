using System.Security.Cryptography;
using System.Text;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

using QRCoder;

namespace Moonlight.Api.Console.Auth;

/// <summary>
/// The console sign-in: the phone code first, then a code from the authenticator. The authenticator is not optional and
/// no console token exists until it has passed. A wrong code counts against the account and locks it for a while.
/// </summary>
public sealed class ConsoleSignInService(
    MoonlightDbContext db,
    ConsoleTokenService tokens,
    ConsoleSecretProtector protector,
    IOptions<ConsoleOptions> options,
    TimeProvider clock,
    AuditLog audit)
{
    public const string Issuer = "Dr booking console";

    // No I, O, 0 or 1: the codes are read off a screen and typed by hand.
    private const string RecoveryAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int RecoveryCodeLength = 10;

    // A hash of nothing anyone knows, checked when the address is unknown so a wrong email costs the same as a wrong
    // password.
    private static readonly string DummyHash = PasswordHash.Create(Guid.NewGuid().ToString("N"));

    private readonly ConsoleOptions _options = options.Value;

    public async Task<ConsoleChallengeDto> StartAsync(string? email, string? password, CancellationToken ct)
    {
        RequireConfigured();
        var user = await FindAdminAsync(email, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (user.PasswordLockedUntil is { } lockedUntil && lockedUntil > now)
        {
            throw new ApiException(
                ErrorCodes.RateLimited,
                "Too many wrong passwords. This account is locked for a few minutes.",
                "محاولات كثيرة بكلمة مرور غير صحيحة. تم إيقاف هذا الحساب بضع دقائق.");
        }

        if (!PasswordHash.Verify(password, user.PasswordHash))
        {
            user.PasswordFailedAttempts++;
            if (user.PasswordFailedAttempts >= _options.MaxPasswordAttempts)
            {
                user.PasswordFailedAttempts = 0;
                user.PasswordLockedUntil = now.AddMinutes(_options.LockoutMinutes);
            }

            await db.SaveChangesAsync(ct);
            throw new ApiException(ErrorCodes.Unauthorized, "Wrong email or password.", "البريد الإلكتروني أو كلمة المرور غير صحيحة.");
        }

        user.PasswordFailedAttempts = 0;
        user.PasswordLockedUntil = null;
        await db.SaveChangesAsync(ct);

        var enrolling = user.TotpEnabledAt is null;
        return new ConsoleChallengeDto(tokens.CreateChallengeToken(user.Id, enrolling), enrolling ? "enrol" : "verify");
    }

    // One answer for an unknown address, a clinic account and a wrong password: the console never says which of them it
    // was, and the hash is checked either way so the answer does not take longer for an address that does not exist.
    private async Task<User> FindAdminAsync(string? email, CancellationToken ct)
    {
        var address = (email ?? "").Trim().ToLowerInvariant();
        var user = address.Length == 0 ? null : await db.Users.FirstOrDefaultAsync(u => u.Email == address, ct);
        if (user is null || user.Role != UserRole.PlatformAdmin || !user.IsActive || user.PasswordHash is null)
        {
            PasswordHash.Verify("not-the-password", DummyHash);
            throw new ApiException(ErrorCodes.Unauthorized, "Wrong email or password.", "البريد الإلكتروني أو كلمة المرور غير صحيحة.");
        }

        return user;
    }

    public async Task<ConsoleEnrolmentDto> EnrolAsync(string? challengeToken, CancellationToken ct)
    {
        RequireConfigured();
        var (user, challengeId) = await ChallengeUserAsync(challengeToken, ct);
        if (user.TotpEnabledAt is not null)
        {
            throw new ApiException(
                ErrorCodes.Forbidden,
                "This account already has an authenticator. Reset it before setting up a new one.",
                "لهذا الحساب تطبيق مصادقة بالفعل. أعد ضبطه قبل إعداد تطبيق جديد.");
        }

        // The QR may be shown more than once inside one sign-in attempt (a reload, a back button), and keeping the secret
        // means the QR that was scanned is still the one that works. It is kept only for the attempt that minted it: a new
        // attempt (a fresh password step) starts clean, so two people who both know the password cannot each scan a QR
        // and both end up holding a working secret.
        var keptPending = false;
        string secret;
        if (user.TotpSecret is not null
            && user.TotpPendingChallengeId == challengeId
            && protector.TryUnprotect(user.TotpSecret, out var pending))
        {
            secret = pending;
            keptPending = true;
        }
        else
        {
            secret = Totp.NewSecret();
            user.TotpSecret = protector.Protect(secret);
        }

        user.TotpFailedAttempts = 0;
        user.TotpLockedUntil = null;
        user.TotpPendingChallengeId = challengeId;

        var now = clock.GetUtcNow().UtcDateTime;
        var codes = new List<string>(_options.RecoveryCodeCount);
        if (!keptPending)
        {
            foreach (var old in await db.ConsoleRecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync(ct))
            {
                db.ConsoleRecoveryCodes.Remove(old);
            }

            for (var i = 0; i < _options.RecoveryCodeCount; i++)
            {
                var plain = NewRecoveryCode();
                codes.Add(plain);
                db.ConsoleRecoveryCodes.Add(new ConsoleRecoveryCode
                {
                    UserId = user.Id,
                    CodeHash = HashRecoveryCode(plain),
                    CreatedAt = now,
                });
            }
        }
        // The recovery codes are stored hashed, so a second look at the same enrolment cannot show them again: the list
        // comes back empty and the console says they were shown once, instead of inventing a set that is not stored.

        await db.SaveChangesAsync(ct);

        return new ConsoleEnrolmentDto(QrPngBase64(Totp.OtpAuthUri(Issuer, user.Phone, secret)), codes, Issuer, user.Phone);
    }

    public async Task<ConsoleSessionDto> VerifyAsync(string? challengeToken, string? code, string? recoveryCode, CancellationToken ct)
    {
        RequireConfigured();
        var (user, _) = await ChallengeUserAsync(challengeToken, ct);
        if (user.TotpSecret is null)
        {
            throw new ApiException(
                ErrorCodes.ValidationFailed,
                "The authenticator has to be set up before signing in.",
                "يجب إعداد تطبيق المصادقة قبل تسجيل الدخول.");
        }

        var now = clock.GetUtcNow();
        if (user.TotpLockedUntil is { } lockedUntil && lockedUntil > now.UtcDateTime)
        {
            throw new ApiException(
                ErrorCodes.RateLimited,
                "Too many wrong codes. This account is locked for a few minutes.",
                "محاولات كثيرة برمز غير صحيح. تم إيقاف هذا الحساب بضع دقائق.");
        }

        // The authenticator is switched on by a code from the authenticator itself. A recovery code is for getting back
        // in afterwards, never for the enrolment step.
        if (!string.IsNullOrWhiteSpace(recoveryCode) && user.TotpEnabledAt is null)
        {
            throw new ApiException(ErrorCodes.OtpInvalid);
        }

        var passed = false;
        long? acceptedStep = null;
        if (!string.IsNullOrWhiteSpace(recoveryCode))
        {
            var hash = HashRecoveryCode(recoveryCode);
            var match = await db.ConsoleRecoveryCodes
                .FirstOrDefaultAsync(c => c.UserId == user.Id && c.CodeHash == hash && c.UsedAt == null, ct);
            if (match is not null)
            {
                match.UsedAt = now.UtcDateTime;
                passed = true;
            }
        }
        else if (protector.TryUnprotect(user.TotpSecret, out var secret) &&
                 Totp.MatchStep(Totp.Base32Decode(secret), code, now) is { } step &&
                 !(user.TotpLastStep is { } lastUsed && step <= lastUsed))
        {
            // A code from a step that has already been used is a replay, not a second sign-in, so it falls through to
            // the failure path below and counts against the account like any other wrong code.
            acceptedStep = step;
            passed = true;
        }

        if (!passed)
        {
            user.TotpFailedAttempts++;
            if (user.TotpFailedAttempts >= _options.MaxTotpAttempts)
            {
                user.TotpFailedAttempts = 0;
                user.TotpLockedUntil = now.UtcDateTime.AddMinutes(_options.LockoutMinutes);
            }

            await db.SaveChangesAsync(ct);
            throw new ApiException(ErrorCodes.OtpInvalid);
        }

        user.TotpFailedAttempts = 0;
        user.TotpLockedUntil = null;
        // The first correct code after enrolment is what switches the authenticator on. Until it arrives the second
        // factor is not enabled, and the console is shut to that account.
        user.TotpEnabledAt ??= now.UtcDateTime;
        user.TotpPendingChallengeId = null;
        if (acceptedStep is { } used)
        {
            user.TotpLastStep = used;
        }

        await db.SaveChangesAsync(ct);

        return new ConsoleSessionDto(tokens.CreateSessionToken(user), tokens.SessionExpiresAt);
    }

    /// <summary>
    /// Changes the console password. It takes the current password, a fresh code from the authenticator, and a new
    /// password of at least <see cref="ConsoleOptions.MinimumPasswordLength"/> characters. A console session is short
    /// and has no refresh token, so the change takes effect for every new sign-in at once and the sessions already open
    /// end by themselves within Console:TokenMinutes.
    /// </summary>
    public async Task ChangePasswordAsync(
        Guid userId,
        string? currentPassword,
        string? totpCode,
        string? newPassword,
        CancellationToken ct)
    {
        RequireConfigured();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || user.Role != UserRole.PlatformAdmin || !user.IsActive || user.PasswordHash is null)
        {
            throw new ApiException(ErrorCodes.Unauthorized);
        }

        var now = clock.GetUtcNow();
        if (user.PasswordLockedUntil is { } lockedUntil && lockedUntil > now.UtcDateTime)
        {
            throw new ApiException(
                ErrorCodes.RateLimited,
                "Too many wrong passwords. This account is locked for a few minutes.",
                "محاولات كثيرة بكلمة مرور غير صحيحة. تم إيقاف هذا الحساب بضع دقائق.");
        }

        // A wrong current password counts against the account exactly as a wrong sign-in does, so this route cannot be
        // used to guess a password that the sign-in page would refuse to guess.
        if (!PasswordHash.Verify(currentPassword, user.PasswordHash))
        {
            user.PasswordFailedAttempts++;
            if (user.PasswordFailedAttempts >= _options.MaxPasswordAttempts)
            {
                user.PasswordFailedAttempts = 0;
                user.PasswordLockedUntil = now.UtcDateTime.AddMinutes(_options.LockoutMinutes);
            }

            await db.SaveChangesAsync(ct);
            throw new ApiException(ErrorCodes.Unauthorized, "Wrong current password.", "كلمة المرور الحالية غير صحيحة.");
        }

        if (user.TotpSecret is null || user.TotpEnabledAt is null)
        {
            throw new ApiException(
                ErrorCodes.ValidationFailed,
                "The authenticator has to be set up before the password can be changed.",
                "يجب إعداد تطبيق المصادقة قبل تغيير كلمة المرور.");
        }

        if (user.TotpLockedUntil is { } totpLocked && totpLocked > now.UtcDateTime)
        {
            throw new ApiException(
                ErrorCodes.RateLimited,
                "Too many wrong codes. This account is locked for a few minutes.",
                "محاولات كثيرة برمز غير صحيح. تم إيقاف هذا الحساب بضع دقائق.");
        }

        long? acceptedStep = null;
        if (protector.TryUnprotect(user.TotpSecret, out var secret) &&
            Totp.MatchStep(Totp.Base32Decode(secret), totpCode, now) is { } step &&
            !(user.TotpLastStep is { } lastUsed && step <= lastUsed))
        {
            acceptedStep = step;
        }

        if (acceptedStep is null)
        {
            user.TotpFailedAttempts++;
            if (user.TotpFailedAttempts >= _options.MaxTotpAttempts)
            {
                user.TotpFailedAttempts = 0;
                user.TotpLockedUntil = now.UtcDateTime.AddMinutes(_options.LockoutMinutes);
            }

            await db.SaveChangesAsync(ct);
            throw new ApiException(ErrorCodes.OtpInvalid);
        }

        // The new password is judged after the two factors pass, so a refusal here never burns an authenticator code.
        new ValidationErrors()
            .Require(
                newPassword is not null && newPassword.Length >= ConsoleOptions.MinimumPasswordLength,
                "newPassword",
                $"newPassword must be at least {ConsoleOptions.MinimumPasswordLength} characters.")
            .Require(newPassword != currentPassword, "newPassword", "newPassword must be different from the current one.")
            .ThrowIfAny();

        user.PasswordHash = PasswordHash.Create(newPassword!);
        user.PasswordFailedAttempts = 0;
        user.PasswordLockedUntil = null;
        user.TotpFailedAttempts = 0;
        user.TotpLockedUntil = null;
        user.TotpLastStep = acceptedStep;
        // The password itself is never written down: the row says who changed it and when, and nothing else.
        audit.Add(user.Email ?? user.Id.ToString(), "admin.password.changed", null, new { userId = user.Id });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Replaces the recovery codes with a fresh set and hands the plain list back once: only their hashes are stored, so
    /// this response is the only time anyone can read them. The password and a live code are both required, so a stolen
    /// session alone cannot mint a new way in.
    /// </summary>
    public async Task<ConsoleRecoveryCodesDto> RegenerateRecoveryCodesAsync(
        Guid userId,
        string? currentPassword,
        string? totpCode,
        CancellationToken ct)
    {
        RequireConfigured();
        var user = await SignedInAdminAsync(userId, ct);
        var now = clock.GetUtcNow();
        var step = await VerifyPasswordAndCodeAsync(user, currentPassword, totpCode, now, ct);

        var codes = await ReplaceRecoveryCodesAsync(user, now, ct);
        user.TotpLastStep = step;
        user.TotpFailedAttempts = 0;
        user.TotpLockedUntil = null;
        audit.Add(user.Email ?? user.Id.ToString(), "admin.recovery-codes.regenerated", null, new { user.Id });
        await db.SaveChangesAsync(ct);
        return new ConsoleRecoveryCodesDto(codes);
    }

    /// <summary>
    /// Switches the authenticator off for the signed-in admin, so a new one can be set up at the next sign-in. The
    /// session this was called from is dead from the next request on, because a console session needs an enrolled
    /// authenticator; the admin signs in again and meets the enrolment step.
    /// </summary>
    public async Task ResetAuthenticatorAsync(Guid userId, string? currentPassword, string? totpCode, CancellationToken ct)
    {
        RequireConfigured();
        var user = await SignedInAdminAsync(userId, ct);
        var now = clock.GetUtcNow();
        await VerifyPasswordAndCodeAsync(user, currentPassword, totpCode, now, ct);

        user.TotpSecret = null;
        user.TotpEnabledAt = null;
        user.TotpLastStep = null;
        user.TotpPendingChallengeId = null;
        user.TotpFailedAttempts = 0;
        user.TotpLockedUntil = null;
        foreach (var code in await db.ConsoleRecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync(ct))
        {
            db.ConsoleRecoveryCodes.Remove(code);
        }

        audit.Add(user.Email ?? user.Id.ToString(), "admin.authenticator.reset", null, new { user.Id });
        await db.SaveChangesAsync(ct);
    }

    private async Task<User> SignedInAdminAsync(Guid userId, CancellationToken ct)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        return user is null || user.Role != UserRole.PlatformAdmin
            ? throw new ApiException(ErrorCodes.Unauthorized)
            : user;
    }

    /// <summary>
    /// The two factors a change to the second factor costs: the password, then a code from the authenticator that is
    /// enrolled now. A wrong answer counts against the account exactly as a wrong sign-in does, so these routes cannot
    /// be used to guess what the sign-in page would refuse to guess. The accepted step is returned for the caller to
    /// record, so the same code cannot be spent twice.
    /// </summary>
    private async Task<long> VerifyPasswordAndCodeAsync(User user, string? currentPassword, string? totpCode, DateTimeOffset now, CancellationToken ct)
    {
        if (user.PasswordLockedUntil is { } lockedUntil && lockedUntil > now.UtcDateTime)
        {
            throw new ApiException(
                ErrorCodes.RateLimited,
                "Too many wrong passwords. This account is locked for a few minutes.",
                "محاولات كثيرة بكلمة مرور غير صحيحة. تم إيقاف هذا الحساب بضع دقائق.");
        }

        if (!PasswordHash.Verify(currentPassword, user.PasswordHash))
        {
            user.PasswordFailedAttempts++;
            if (user.PasswordFailedAttempts >= _options.MaxPasswordAttempts)
            {
                user.PasswordFailedAttempts = 0;
                user.PasswordLockedUntil = now.UtcDateTime.AddMinutes(_options.LockoutMinutes);
            }

            await db.SaveChangesAsync(ct);
            throw new ApiException(ErrorCodes.Unauthorized, "Wrong current password.", "كلمة المرور الحالية غير صحيحة.");
        }

        if (user.TotpSecret is null || user.TotpEnabledAt is null)
        {
            throw new ApiException(
                ErrorCodes.ValidationFailed,
                "The authenticator has to be set up before this can be changed.",
                "يجب إعداد تطبيق المصادقة قبل إجراء هذا التغيير.");
        }

        if (user.TotpLockedUntil is { } totpLocked && totpLocked > now.UtcDateTime)
        {
            throw new ApiException(
                ErrorCodes.RateLimited,
                "Too many wrong codes. This account is locked for a few minutes.",
                "محاولات كثيرة برمز غير صحيح. تم إيقاف هذا الحساب بضع دقائق.");
        }

        long? acceptedStep = null;
        if (protector.TryUnprotect(user.TotpSecret, out var secret) &&
            Totp.MatchStep(Totp.Base32Decode(secret), totpCode, now) is { } step &&
            !(user.TotpLastStep is { } lastUsed && step <= lastUsed))
        {
            acceptedStep = step;
        }

        if (acceptedStep is null)
        {
            user.TotpFailedAttempts++;
            if (user.TotpFailedAttempts >= _options.MaxTotpAttempts)
            {
                user.TotpFailedAttempts = 0;
                user.TotpLockedUntil = now.UtcDateTime.AddMinutes(_options.LockoutMinutes);
            }

            await db.SaveChangesAsync(ct);
            throw new ApiException(ErrorCodes.OtpInvalid);
        }

        user.PasswordFailedAttempts = 0;
        user.PasswordLockedUntil = null;
        return acceptedStep.Value;
    }

    /// <summary>Deletes every recovery code the account has and mints a fresh set, returning the plain codes once.</summary>
    private async Task<IReadOnlyList<string>> ReplaceRecoveryCodesAsync(User user, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var old in await db.ConsoleRecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync(ct))
        {
            db.ConsoleRecoveryCodes.Remove(old);
        }

        var codes = new List<string>(_options.RecoveryCodeCount);
        for (var i = 0; i < _options.RecoveryCodeCount; i++)
        {
            var plain = NewRecoveryCode();
            codes.Add(plain);
            db.ConsoleRecoveryCodes.Add(new ConsoleRecoveryCode
            {
                UserId = user.Id,
                CodeHash = HashRecoveryCode(plain),
                CreatedAt = now.UtcDateTime,
            });
        }

        return codes;
    }

    private async Task<(User User, Guid ChallengeId)> ChallengeUserAsync(string? challengeToken, CancellationToken ct)
    {
        var challenge = await tokens.ReadChallengeAsync(challengeToken);
        if (challenge is null)
        {
            // The challenge only exists after a correct password, so saying that the step expired gives nothing away
            // about which address exists, and it stops the code step from answering "wrong password".
            throw new ApiException(ErrorCodes.SessionExpired);
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == challenge.UserId, ct);
        if (user is null || user.Role != UserRole.PlatformAdmin || !user.IsActive)
        {
            throw new ApiException(ErrorCodes.Unauthorized);
        }

        return (user, challenge.ChallengeId);
    }

    private void RequireConfigured()
    {
        if (!_options.IsConfigured)
        {
            throw new ApiException(
                ErrorCodes.FeatureDisabled,
                "The console is not configured on this environment.",
                "لوحة المشرف العام غير مُعدّة على هذه البيئة.");
        }
    }

    private static string NewRecoveryCode()
    {
        var chars = new char[RecoveryCodeLength];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = RecoveryAlphabet[RandomNumberGenerator.GetInt32(RecoveryAlphabet.Length)];
        }

        return $"{new string(chars, 0, 5)}-{new string(chars, 5, 5)}";
    }

    private static string HashRecoveryCode(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code.Replace("-", "").Trim().ToUpperInvariant()))).ToLowerInvariant();

    private static string QrPngBase64(string payload)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        return Convert.ToBase64String(new PngByteQRCode(data).GetGraphic(10));
    }
}
