namespace Moonlight.Api.Domain;

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public required string Phone { get; set; }

    public string? FullName { get; set; }

    public UserRole Role { get; set; }

    public string PreferredLanguage { get; set; } = "ar";

    public bool IsActive { get; set; } = true;

    public bool WhatsAppOptIn { get; set; } = true;

    public bool MarketingOptIn { get; set; } = true;

    public DateTime CreatedAt { get; set; }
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

public class RefreshToken
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    public required string TokenHash { get; set; }

    public Guid FamilyId { get; set; }

    // The clinic this session answers for, so a refresh keeps the clinic the person signed in to.
    public Guid? ClinicId { get; set; }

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
