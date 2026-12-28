using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Auth;
using Moonlight.Api.Infrastructure.Sms;
using Moonlight.Api.Infrastructure.WhatsApp;

namespace Moonlight.Api.Features.Auth;

// The fixed development OTP. Registered in the container only when the host is not Production.
public sealed record FixedOtpBypass(string Code);

public sealed class AuthService(
    MoonlightDbContext db,
    TokenService tokens,
    ISmsSender sms,
    IWhatsAppSender whatsApp,
    IOptions<WhatsAppOptions> whatsAppOptions,
    FeatureService features,
    ClinicConfig clinic,
    TimeProvider clock,
    ILogger<AuthService> logger,
    OtpSendBudget otpBudget,
    IOptions<AuthOptions> authOptions,
    FixedOtpBypass? fixedOtp = null)
{
    public const int OtpTtlMinutes = 5;
    public const int MaxOtpAttempts = 5;

    /// <summary>
    /// Sends a login code. Returns the code only when <c>Auth:ShowOtpInResponse</c> is on and this phone may see it, so
    /// the caller can hand it to a test phone; every other case gets null and the response carries nothing.
    /// </summary>
    public async Task<string?> RequestOtpAsync(string? phoneInput, CancellationToken ct)
    {
        var phone = PhoneNumber.Normalize(phoneInput);

        // Decided before anything is sent: a staff number is refused the code unless it is listed, and the send path
        // below must not be able to hand it back by accident.
        var canReveal = await CanRevealOtpAsync(phone, ct);

        // The day's platform-wide ceiling, checked before anything is written: a refused request must not invalidate the
        // code the patient already has.
        if (!otpBudget.TryConsume())
        {
            throw new ApiException(ErrorCodes.RateLimited);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var code = TokenService.NewOtpCode();

        // Only the newest code for a phone is ever valid.
        await db.OtpCodes.Where(o => o.Phone == phone).ExecuteDeleteAsync(ct);
        db.OtpCodes.Add(new OtpCode
        {
            Phone = phone,
            CodeHash = tokens.HashOtp(phone, code),
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(OtpTtlMinutes),
        });
        await db.SaveChangesAsync(ct);

        // With whatsappOtp on, the code goes out on WhatsApp (decision 3: no SMS). If WhatsApp fails, SMS is the fallback so login never breaks.
        if (features.IsEnabled(FeatureKeys.WhatsappOtp))
        {
            var settings = whatsAppOptions.Value;
            var template = string.IsNullOrWhiteSpace(settings.OtpTemplate) ? "otp_code" : settings.OtpTemplate;
            try
            {
                await whatsApp.SendAsync(phone, template, settings.LanguageCodeAr, [code], ct);
                return canReveal ? code : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "WhatsApp login code failed for {Phone}; falling back to SMS.", PhoneNumber.Mask(phone));
            }
        }

        await sms.SendAsync(phone, $"رمز التحقق الخاص بك في {clinic.Name.Ar}: {code} / Your {clinic.Name.En} code: {code}", ct);
        return canReveal ? code : null;
    }

    /// <summary>
    /// Whether this response may carry the login code. The switch has to be on first. A patient number gets the code; a
    /// number holding a staff, doctor, clinic admin or platform admin role gets it only when it is listed in
    /// <c>Auth:ShowOtpStaffPhones</c>, because that code opens a clinic rather than one patient's own bookings. A number
    /// with no account yet has no roles to resolve, so it is treated as a patient.
    /// </summary>
    private async Task<bool> CanRevealOtpAsync(string phone, CancellationToken ct)
    {
        if (!authOptions.Value.ShowOtpInResponse)
        {
            return false;
        }

        if (!await HoldsStaffRoleAsync(phone, ct))
        {
            return true;
        }

        return authOptions.Value.ShowOtpStaffPhones.Any(listed =>
            PhoneNumber.TryNormalize(listed, out var listedE164) && listedE164 == phone);
    }

    // Any of the four staff-ish roles counts, wherever it is held: the account's own role, a clinic staff row, or a
    // membership as a doctor, a clinic staff member or the clinic's admin.
    private async Task<bool> HoldsStaffRoleAsync(string phone, CancellationToken ct)
    {
        var account = await db.Users.AsNoTracking()
            .Where(u => u.Phone == phone)
            .Select(u => new
            {
                u.Role,
                IsClinicStaff = db.ClinicStaff.Any(s => s.UserId == u.Id),
                HasStaffMembership = db.Memberships.Any(m => m.UserId == u.Id &&
                    (m.Role == UserRole.Doctor || m.Role == UserRole.ClinicStaff || m.IsClinicAdmin)),
            })
            .FirstOrDefaultAsync(ct);

        return account is not null &&
            (account.Role != UserRole.Patient || account.IsClinicStaff || account.HasStaffMembership);
    }

    public async Task<(User User, bool IsNew)> VerifySignInCodeAsync(string? phoneInput, string? code, CancellationToken ct)
    {
        var phone = PhoneNumber.Normalize(phoneInput);
        new ValidationErrors()
            .Require(code is { Length: 6 } && code.All(char.IsAsciiDigit), "code", "code must be 6 digits.")
            .ThrowIfAny();

        var usedFixedOtp = await CheckOtpAsync(phone, code!, ct);

        var now = clock.GetUtcNow().UtcDateTime;
        var user = await db.Users.FirstOrDefaultAsync(u => u.Phone == phone, ct);
        var isNew = user is null;
        if (user is null)
        {
            user = new User { Phone = phone, Role = UserRole.Patient, CreatedAt = now };
            db.Users.Add(user);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // A concurrent verify created the same user first.
                db.Entry(user).State = EntityState.Detached;
                user = await db.Users.FirstAsync(u => u.Phone == phone, ct);
                isNew = false;
            }
        }

        // The fixed code is a development shortcut for test accounts only. A platform admin never signs in with it on any
        // environment: that one account configures every clinic on the platform.
        if (usedFixedOtp && user.Role == UserRole.PlatformAdmin)
        {
            throw new ApiException(ErrorCodes.OtpInvalid);
        }

        if (!user.IsActive)
        {
            throw new ApiException(ErrorCodes.Forbidden, "This account has been deactivated.", "تم تعطيل هذا الحساب.");
        }

        return (user, isNew);
    }

    /// <summary>
    /// The first factor on its own: checks the phone code and returns the account it belongs to, without issuing any
    /// token. The console uses it so that nothing is signed until the authenticator code has passed too.
    /// </summary>
    /// <summary>
    /// Signs in. <paramref name="kind"/> is the session the caller asked for: a patient session answers for the patient
    /// alone, even when the same phone also runs a clinic, and everything else is the account's own session as before.
    /// </summary>
    public async Task<AuthResponse> VerifyOtpAsync(string? phoneInput, string? code, SessionKind kind, CancellationToken ct)
    {
        var (user, isNew) = await VerifySignInCodeAsync(phoneInput, code, ct);

        // A platform admin never takes a clinic token, whatever code it signed in with: the console is its only door and
        // that door needs the authenticator. Without this, the phone code alone would open /api/v1/admin.
        if (user.Role == UserRole.PlatformAdmin)
        {
            throw new ApiException(ErrorCodes.OtpInvalid);
        }

        return await IssueAsync(user, Guid.NewGuid(), isNew, ct, kind: kind);
    }

    /// <summary>
    /// Signs in to one of the person's clinics: the token answers for the clinic they chose. A clinic they hold no
    /// membership in is a 404, so a guessed id tells them nothing.
    /// </summary>
    public async Task<AuthResponse> ChooseClinicAsync(Guid userId, Guid? clinicId, SessionKind kind, CancellationToken ct)
    {
        // A patient session cannot trade itself for a clinic session: the app's session answers for the patient alone, and
        // without this the doctor's own app session could open their clinic (CS0, Dec 28, 2026).
        if (kind == SessionKind.Patient)
        {
            throw new ApiException(ErrorCodes.SessionNotStaff);
        }

        new ValidationErrors().Require(clinicId is not null, "clinicId", "clinicId is required.").ThrowIfAny();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct) ?? throw ApiException.NotFound();
        // A clinic that has been switched off cannot be signed in to, and neither can one the person no longer belongs to.
        if (!user.IsActive || !await db.Memberships.AnyAsync(m => m.UserId == user.Id && m.ClinicId == clinicId && m.Clinic!.IsActive, ct))
        {
            throw ApiException.NotFound();
        }

        return await IssueAsync(user, Guid.NewGuid(), false, ct, clinicId);
    }

    public async Task<AuthResponse> RefreshAsync(string? refreshToken, CancellationToken ct)
    {
        new ValidationErrors().Require(!string.IsNullOrWhiteSpace(refreshToken), "refreshToken", "refreshToken is required.").ThrowIfAny();

        var now = clock.GetUtcNow().UtcDateTime;
        var hash = TokenService.HashRefreshToken(refreshToken!);
        var stored = await db.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash, ct)
            ?? throw new ApiException(ErrorCodes.Unauthorized);

        // Atomic claim: only one caller can rotate a given token.
        var claimed = stored.RevokedAt is null && stored.ExpiresAt > now
            && await db.RefreshTokens.Where(t => t.Id == stored.Id && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct) == 1;
        if (!claimed)
        {
            if (stored.RevokedAt is not null || stored.ExpiresAt > now)
            {
                // A rotated token showed up again: assume it leaked and kill the whole family.
                logger.LogWarning("Refresh token reuse detected for user {UserId}; revoking family {FamilyId}.", stored.UserId, stored.FamilyId);
                await RevokeFamilyAsync(stored.FamilyId, now, ct);
            }

            throw new ApiException(ErrorCodes.Unauthorized);
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == stored.UserId, ct)
            ?? throw new ApiException(ErrorCodes.Unauthorized);
        if (!user.IsActive)
        {
            await RevokeFamilyAsync(stored.FamilyId, now, ct);
            throw new ApiException(ErrorCodes.Unauthorized);
        }

        // A platform admin has no ordinary session at all: the console is its only door, and that door takes the password
        // and the authenticator. A refresh token that predates the rule ends here, and its whole family goes with it.
        if (user.Role == UserRole.PlatformAdmin)
        {
            logger.LogWarning("Refusing a refresh token for the platform admin {UserId}; revoking family {FamilyId}.", user.Id, stored.FamilyId);
            await RevokeFamilyAsync(stored.FamilyId, now, ct);
            throw new ApiException(ErrorCodes.Unauthorized);
        }

        // The clinic the session answers for is re-checked on every refresh: a membership removed since sign-in, or a
        // clinic switched off, ends the session instead of handing out a token for a clinic the person has left.
        if (stored.ClinicId is { } clinicId
            && !await db.Memberships.AnyAsync(m => m.UserId == user.Id && m.ClinicId == clinicId && m.Clinic!.IsActive, ct))
        {
            await RevokeFamilyAsync(stored.FamilyId, now, ct);
            throw new ApiException(ErrorCodes.Unauthorized);
        }

        // The session keeps the kind it signed in with, so a patient session can never refresh into a clinic session.
        return await IssueAsync(user, stored.FamilyId, false, ct, stored.ClinicId, stored.Kind);
    }

    public async Task LogoutAsync(Guid userId, string? refreshToken, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            var hash = TokenService.HashRefreshToken(refreshToken);
            var familyId = await db.RefreshTokens
                .Where(t => t.TokenHash == hash && t.UserId == userId)
                .Select(t => (Guid?)t.FamilyId)
                .FirstOrDefaultAsync(ct);
            if (familyId is { } family)
            {
                await RevokeFamilyAsync(family, now, ct);
            }

            return;
        }

        await db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
    }

    // Every clinic this person may act for, so the app can offer the choice without another round trip.
    private async Task<IReadOnlyList<MembershipDto>> MembershipsAsync(User user, CancellationToken ct)
    {
        if (user.Role is not (UserRole.Doctor or UserRole.ClinicStaff))
        {
            return [];
        }

        var rows = await db.Memberships.AsNoTracking()
            .Where(m => m.UserId == user.Id)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .Select(m => new { m.ClinicId, m.Clinic!.NameAr, m.Clinic.NameEn, m.Role, m.IsClinicAdmin })
            .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return [];
        }

        // Only a doctor has a doctor row: reception and the clinic admin are members of the clinic with no profile of
        // their own, so their membership answers no doctor id at all. A zero GUID is not an id: a client that reads it as
        // one asks for a doctor nobody has.
        var doctorIds = await db.Doctors.Where(d => d.UserId == user.Id)
            .ToDictionaryAsync(d => d.ClinicId, d => (Guid?)d.Id, ct);
        return rows
            .Select(m => new MembershipDto(m.ClinicId, m.NameAr, m.NameEn, m.Role, m.IsClinicAdmin, doctorIds.GetValueOrDefault(m.ClinicId)))
            .ToList();
    }

    private Task<int> RevokeFamilyAsync(Guid familyId, DateTime now, CancellationToken ct) =>
        db.RefreshTokens.Where(t => t.FamilyId == familyId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);

    // Returns whether the fixed development code answered, so the caller can refuse it for the accounts it must never open.
    private async Task<bool> CheckOtpAsync(string phone, string code, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (fixedOtp is not null && code == fixedOtp.Code)
        {
            await db.OtpCodes.Where(o => o.Phone == phone).ExecuteDeleteAsync(ct);
            return true;
        }

        var otp = await db.OtpCodes.Where(o => o.Phone == phone).OrderByDescending(o => o.CreatedAt).FirstOrDefaultAsync(ct)
            ?? throw new ApiException(ErrorCodes.OtpInvalid);
        if (otp.ExpiresAt <= now)
        {
            await db.OtpCodes.Where(o => o.Phone == phone).ExecuteDeleteAsync(ct);
            throw new ApiException(ErrorCodes.OtpExpired);
        }

        var matches = System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(otp.CodeHash),
            System.Text.Encoding.UTF8.GetBytes(tokens.HashOtp(phone, code)));
        if (!matches)
        {
            otp.Attempts++;
            if (otp.Attempts >= MaxOtpAttempts)
            {
                db.OtpCodes.Remove(otp);
            }

            await db.SaveChangesAsync(ct);
            throw new ApiException(ErrorCodes.OtpInvalid);
        }

        await db.OtpCodes.Where(o => o.Phone == phone).ExecuteDeleteAsync(ct);
        return false;
    }

    private async Task<AuthResponse> IssueAsync(User user, Guid familyId, bool isNew, CancellationToken ct, Guid? chosenClinic = null, SessionKind kind = SessionKind.Account)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        // A patient session carries no clinic at all: no clinic id, no doctor id and no memberships, so no screen that
        // reads the token's scope can reach a clinic through it.
        (Guid? ClinicId, Guid? DoctorId, bool IsClinicAdmin) scope = kind == SessionKind.Patient
            ? (null, null, false)
            : await db.LoadScopeAsync(user, chosenClinic, ct);

        var refresh = TokenService.NewRefreshToken();
        db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            FamilyId = familyId,
            ClinicId = scope.ClinicId,
            Kind = kind,
            TokenHash = TokenService.HashRefreshToken(refresh),
            CreatedAt = now,
            ExpiresAt = now + tokens.RefreshLifetime,
        });
        await db.SaveChangesAsync(ct);

        var role = kind == SessionKind.Patient ? UserRole.Patient : user.Role;
        var dto = new UserDto(user.Id, user.Phone, user.FullName, role, user.PreferredLanguage, scope.ClinicId, scope.DoctorId, scope.IsClinicAdmin, user.WhatsAppOptIn, user.MarketingOptIn, user.GovernorateId, user.CityId);
        IReadOnlyList<MembershipDto> memberships = kind == SessionKind.Patient
            ? Array.Empty<MembershipDto>()
            : await MembershipsAsync(user, ct);
        return new AuthResponse(tokens.CreateAccessToken(user, scope.ClinicId, scope.DoctorId, kind), refresh, tokens.AccessTokenSeconds, isNew, dto, memberships);
    }
}
