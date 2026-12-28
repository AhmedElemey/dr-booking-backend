using Moonlight.Api.Common;
using Moonlight.Api.Domain;

namespace Moonlight.Api.Features.Auth;

public sealed record OtpRequestDto(string? Phone);

/// <summary>
/// The OTP request answer when <c>Auth:ShowOtpInResponse</c> is on: the code itself, for a test phone. A staff number
/// gets it only when it is listed in <c>Auth:ShowOtpStaffPhones</c>. The client still asks the user to type it, and the
/// response is bodyless on every other host.
/// </summary>
public sealed record OtpRequestedDto(string DevOtp);

/// <summary>
/// The sign-in code and the session the client is asking for. <c>Session</c> is absent for the dashboard and the console;
/// the app and the website send <c>patient</c>, which answers for the patient alone even when the same phone runs a clinic
/// (CS0, Dec 28, 2026).
/// </summary>
public sealed record OtpVerifyDto(string? Phone, string? Code, string? Session = null);

public static class SessionKinds
{
    /// <summary>The session a client asked for: nothing means the account's own session, exactly as before.</summary>
    public static SessionKind Parse(string? value) => string.IsNullOrWhiteSpace(value)
        ? SessionKind.Account
        : value.Trim().ToLowerInvariant() switch
        {
            "patient" => SessionKind.Patient,
            _ => throw ApiException.Validation("session", "session must be 'patient' when it is sent."),
        };
}

public sealed record RefreshDto(string? RefreshToken);

public sealed record LogoutDto(string? RefreshToken);

public sealed record UserDto(
    Guid Id,
    string Phone,
    string? FullName,
    UserRole Role,
    string PreferredLanguage,
    Guid? ClinicId,
    Guid? DoctorId,
    bool IsClinicAdmin,
    bool WhatsAppOptIn,
    bool MarketingOptIn,
    Guid? GovernorateId,
    Guid? CityId);

/// <summary>One clinic this person may act for, and the role they hold there. The app shows these after login.</summary>
public sealed record MembershipDto(Guid ClinicId, string ClinicNameAr, string ClinicNameEn, UserRole Role, bool IsClinicAdmin, Guid? DoctorId);

public sealed record AuthResponse(
    string AccessToken,
    string RefreshToken,
    int ExpiresIn,
    bool IsNewUser,
    UserDto User,
    IReadOnlyList<MembershipDto> Memberships);

/// <summary>The clinic a person with more than one membership signs in to.</summary>
public sealed record ChooseClinicDto(Guid? ClinicId);
