using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;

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

    /// <summary>
    /// Change the password of the signed-in console account: the current password, a code from the authenticator, and a
    /// new password of at least twelve characters.
    /// </summary>
    [HttpPost("password")]
    [Authorize(AuthenticationSchemes = ConsoleOptions.Scheme, Roles = Roles.PlatformAdmin)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ConsoleChangePasswordRequest request,
        CurrentUser current,
        CancellationToken ct)
    {
        await signIn.ChangePasswordAsync(current.Id, request.CurrentPassword, request.TotpCode, request.NewPassword, ct);
        return NoContent();
    }
}
