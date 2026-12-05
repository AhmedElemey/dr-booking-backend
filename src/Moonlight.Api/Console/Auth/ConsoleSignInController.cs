using Microsoft.AspNetCore.Mvc;

namespace Moonlight.Api.Console.Auth;

[ApiController]
[Route("api/v1/console/session")]
public sealed class ConsoleSignInController(ConsoleSignInService signIn) : ControllerBase
{
    /// <summary>The email and password. Answers with the short-lived challenge the authenticator step needs, never a session.</summary>
    [HttpPost]
    public async Task<ConsoleChallengeDto> Start([FromBody] ConsoleStartRequest request, CancellationToken ct) =>
        await signIn.StartAsync(request.Email, request.Password, ct);

    /// <summary>First sign-in only: the QR to scan and the recovery codes, which are shown once and never again.</summary>
    [HttpPost("totp/enrol")]
    public async Task<ConsoleEnrolmentDto> Enrol([FromBody] ConsoleChallengeRequest request, CancellationToken ct) =>
        await signIn.EnrolAsync(request.ChallengeToken, ct);

    /// <summary>The authenticator code, or one recovery code. Answers with the short console session.</summary>
    [HttpPost("totp")]
    public async Task<ConsoleSessionDto> Verify([FromBody] ConsoleVerifyRequest request, CancellationToken ct) =>
        await signIn.VerifyAsync(request.ChallengeToken, request.Code, request.RecoveryCode, ct);
}
