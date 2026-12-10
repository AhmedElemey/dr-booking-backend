namespace Moonlight.Api.Console.Auth;

public sealed record ConsoleStartRequest(string? Email, string? Password);

public sealed record ConsoleChallengeRequest(string? ChallengeToken);

public sealed record ConsoleVerifyRequest(string? ChallengeToken, string? Code, string? RecoveryCode);

/// <summary>A password change: what the account has now, a code from its authenticator, and what it should have instead.</summary>
public sealed record ConsoleChangePasswordRequest(string? CurrentPassword, string? TotpCode, string? NewPassword);

/// <summary>A change to the second factor: the account's password and a live code from the authenticator it has now.</summary>
public sealed record ConsoleSecretRequest(string? CurrentPassword, string? TotpCode);

/// <summary>A fresh set of recovery codes, in the clear for the one response that mints them: only their hashes are stored.</summary>
public sealed record ConsoleRecoveryCodesDto(IReadOnlyList<string> RecoveryCodes);

/// <summary>What the sign-in needs next: "enrol" for a first authenticator, "verify" for the usual code.</summary>
public sealed record ConsoleChallengeDto(string ChallengeToken, string NextStep);

/// <summary>The QR is returned as PNG bytes so the secret never lands in storage, a log or a response field of its own.</summary>
public sealed record ConsoleEnrolmentDto(string QrPngBase64, IReadOnlyList<string> RecoveryCodes, string Issuer, string Account);

public sealed record ConsoleSessionDto(string Token, DateTime ExpiresAt);
