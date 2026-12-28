namespace Moonlight.Api.Domain;

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public required string Phone { get; set; }

    public string? FullName { get; set; }

    public UserRole Role { get; set; }

    public string PreferredLanguage { get; set; } = "ar";

    // Where the patient is: the governorate and city they picked in their profile, from the platform's place list.
    // Optional, and only ever used to show clinics near them first; the filters keep working without it.
    public Guid? GovernorateId { get; set; }

    public Guid? CityId { get; set; }

    public bool IsActive { get; set; } = true;

    public bool WhatsAppOptIn { get; set; } = true;

    public bool MarketingOptIn { get; set; } = true;

    public DateTime CreatedAt { get; set; }

    // The console's second factor. The secret is stored protected by the data protection key ring, never in the clear,
    // and it is never returned by any endpoint after enrolment.
    public string? TotpSecret { get; set; }

    public DateTime? TotpEnabledAt { get; set; }

    public int TotpFailedAttempts { get; set; }

    public DateTime? TotpLockedUntil { get; set; }

    // The last thirty-second step a code was accepted for, so one code cannot be used twice inside its own step.
    public long? TotpLastStep { get; set; }

    // Which sign-in attempt the pending secret belongs to. A reload inside one attempt keeps the same QR; a new attempt
    // mints a new secret and fresh recovery codes, so two people who both know the password can never each scan a QR
    // and both end up holding a working secret.
    public Guid? TotpPendingChallengeId { get; set; }

    // The console's first factor. A platform admin signs in with an email and a password, then the authenticator: no
    // phone code opens the console, so this is the only door that account has.
    public string? Email { get; set; }

    public string? PasswordHash { get; set; }

    public int PasswordFailedAttempts { get; set; }

    public DateTime? PasswordLockedUntil { get; set; }
}

// One console recovery code: stored hashed, shown once when it is created, and usable once.
public class ConsoleRecoveryCode
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    public User? User { get; set; }

    public required string CodeHash { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UsedAt { get; set; }
}

public class ClinicStaff
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    public User? User { get; set; }

    public Guid ClinicId { get; set; }

    public Clinic? Clinic { get; set; }

    // Clinic admin: manages the clinic's staff and sensitive corrections (status correction, refunds). Ordinary reception has this off.
    public bool IsAdmin { get; set; }
}

public class OtpCode
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public required string Phone { get; set; }

    public required string CodeHash { get; set; }

    public DateTime ExpiresAt { get; set; }

    public int Attempts { get; set; }

    public DateTime CreatedAt { get; set; }
}

// What a session answers for. The account's own role is not enough once one phone is both a patient in the app and a
// doctor in a clinic: the app's session says Patient here, so nothing it does can open a clinic (CS0, Dec 28, 2026).
public enum SessionKind
{
    Account = 0,
    Patient = 1,
}

public class RefreshToken
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    public required string TokenHash { get; set; }

    public Guid FamilyId { get; set; }

    // The clinic this session answers for, so a refresh keeps the clinic the person signed in to.
    public Guid? ClinicId { get; set; }

    // The kind of session this token belongs to, so a refresh can never turn a patient session into a staff one.
    public SessionKind Kind { get; set; } = SessionKind.Account;

    public DateTime ExpiresAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    public DateTime CreatedAt { get; set; }
}

public class DeviceToken
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    public required string FcmToken { get; set; }

    public DevicePlatform Platform { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// The last time this device registered itself. The app registers its token every time it opens, so this is the
    /// device's last sign of life and the only fair way to decide which registration is stale: CreatedAt says when a
    /// token was first seen, which never moves, so a phone in daily use could look older than one that never came back.
    /// </summary>
    public DateTime LastSeenAt { get; set; }
}
