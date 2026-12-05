using System.Security.Claims;

using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure.Auth;

namespace Moonlight.Api.Console.Auth;

/// <summary>
/// Mints the two tokens the console needs. The challenge is only good for finishing a sign-in and can never act as a
/// session; the session is short and has no refresh.
/// </summary>
public sealed class ConsoleTokenService(IOptions<ConsoleOptions> options, TimeProvider clock)
{
    public const string ChallengePurpose = "console-challenge";
    public const string SessionPurpose = "console";
    private const string PurposeClaim = "purpose";
    private const string ChallengeIdClaim = "cid";

    /// <summary>The slack allowed either side of a token's window, so a slightly slow hand-off still passes.</summary>
    public static readonly TimeSpan Skew = TimeSpan.FromSeconds(30);

    private readonly ConsoleOptions _options = options.Value;

    public string CreateChallengeToken(Guid userId, bool enrolling = false) =>
        Create(userId, ChallengePurpose, enrolling ? _options.EnrolmentChallengeMinutes : _options.ChallengeMinutes);

    public string CreateSessionToken(User user) => Create(user.Id, SessionPurpose, _options.TokenMinutes);

    public DateTime SessionExpiresAt => clock.GetUtcNow().UtcDateTime.AddMinutes(_options.TokenMinutes);

    /// <summary>
    /// The challenge a console sign-in step was issued under: who it is for, and which attempt it belongs to. The attempt
    /// id is what lets a second look inside one attempt keep its QR while a new attempt starts clean.
    /// </summary>
    public sealed record ConsoleChallenge(Guid UserId, Guid ChallengeId);

    public async Task<ConsoleChallenge?> ReadChallengeAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !_options.IsConfigured)
        {
            return null;
        }

        var parameters = Parameters();
        parameters.ValidateLifetime = false;
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, parameters);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || !IsLive(jwt, clock.GetUtcNow()))
        {
            return null;
        }

        if (jwt.GetClaim(PurposeClaim)?.Value != ChallengePurpose)
        {
            return null;
        }

        if (!Guid.TryParse(jwt.GetClaim("sub")?.Value, out var userId) || userId == Guid.Empty)
        {
            return null;
        }

        return Guid.TryParse(jwt.GetClaim(ChallengeIdClaim)?.Value, out var challengeId) && challengeId != Guid.Empty
            ? new ConsoleChallenge(userId, challengeId)
            : null;
    }

    public TokenValidationParameters Parameters() => new()
    {
        ValidIssuer = _options.Issuer,
        ValidAudience = _options.Audience,
        IssuerSigningKey = TokenService.SigningKey(_options.JwtKey),
        ValidateIssuerSigningKey = true,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        NameClaimType = "sub",
        RoleClaimType = "role",
        ClockSkew = Skew,
    };

    /// <summary>
    /// Whether the token's own window covers this moment. The window is read against the clock that minted the token
    /// rather than the host's, so the two can never disagree about whether a session is still good.
    /// </summary>
    public static bool IsLive(JsonWebToken jwt, DateTimeOffset now) =>
        (jwt.ValidFrom == default || jwt.ValidFrom <= now.UtcDateTime.Add(Skew))
        && (jwt.ValidTo == default || jwt.ValidTo >= now.UtcDateTime.Subtract(Skew));

    private string Create(Guid userId, string purpose, int minutes)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(minutes),
            Subject = new ClaimsIdentity(
            [
                new Claim("sub", userId.ToString()),
                new Claim("role", UserRole.PlatformAdmin.ToString()),
                new Claim(PurposeClaim, purpose),
                new Claim(ChallengeIdClaim, Guid.NewGuid().ToString()),
            ]),
            SigningCredentials = new SigningCredentials(TokenService.SigningKey(_options.JwtKey), SecurityAlgorithms.HmacSha256),
        });
    }
}
