using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;

namespace Moonlight.Api.Features.Auth;

[ApiController]
[Route("api/v1/auth")]
[Produces("application/json")]
public class AuthController(AuthService auth, CurrentUser current) : ControllerBase
{
    /// <summary>Send a 6-digit OTP by SMS to a phone number.</summary>
    /// <remarks>
    /// Rate limited: 1 per minute and 5 per hour per phone, 60 per hour per IP. On a host with
    /// <c>Auth:ShowOtpInResponse</c> on (development and staging only) the response also carries the code in
    /// <c>devOtp</c>, so a test phone can sign in before a real SMS provider is wired. A number holding a staff, doctor,
    /// clinic admin or platform admin role is left out of that unless it is listed in <c>Auth:ShowOtpStaffPhones</c>.
    /// </remarks>
    [HttpPost("otp/request")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(OtpRequestedDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> RequestOtp(OtpRequestDto request, CancellationToken ct)
    {
        var devOtp = await auth.RequestOtpAsync(request.Phone, ct);
        // No reveal: the response stays bodyless, exactly as every client already expects.
        return devOtp is null ? NoContent() : Ok(new OtpRequestedDto(devOtp));
    }

    /// <summary>Verify an OTP and obtain an access/refresh token pair. Unknown phones become Patient users.</summary>
    [HttpPost("otp/verify")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    public async Task<AuthResponse> VerifyOtp(OtpVerifyDto request, CancellationToken ct) =>
        await auth.VerifyOtpAsync(request.Phone, request.Code, SessionKinds.Parse(request.Session), ct);

    /// <summary>Sign in to one of the caller's clinics: the new token pair answers for that clinic. A clinic the caller holds no membership in is a 404.</summary>
    [HttpPost("clinic")]
    [Authorize]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<AuthResponse> ChooseClinic(ChooseClinicDto request, CancellationToken ct) =>
        await auth.ChooseClinicAsync(current.Id, request.ClinicId, current.SessionKind, ct);

    /// <summary>Exchange a refresh token for a new token pair. The old refresh token is rotated out; reusing it revokes the family.</summary>
    [HttpPost("refresh")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
    public async Task<AuthResponse> Refresh(RefreshDto request, CancellationToken ct) =>
        await auth.RefreshAsync(request.RefreshToken, ct);

    /// <summary>Revoke the refresh-token family of the given token (or all of the caller's tokens when none is sent).</summary>
    [HttpPost("logout")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Logout(LogoutDto? request, CancellationToken ct)
    {
        await auth.LogoutAsync(current.Id, request?.RefreshToken, ct);
        return NoContent();
    }
}
