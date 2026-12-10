using Moonlight.Api.Common;
using Moonlight.Api.Console.Auth;

namespace Moonlight.Api.Console.Features.Admins;

/// <summary>
/// The signed-in admin's own security settings, and nobody else's: the account list is the admins route. Every change
/// here costs the current password and a live code, so a stolen session alone cannot re-key the second factor.
/// </summary>
public static class SecurityEndpoints
{
    public static void MapConsoleSecurity(this RouteGroupBuilder api)
    {
        var security = api.MapGroup("security").WithTags("Security");

        security.MapGet("", (CurrentUser current, PlatformAdminService admins, CancellationToken ct) =>
            admins.SelfAsync(current.Id, ct));

        security.MapPost("recovery-codes", (ConsoleSecretRequest request, CurrentUser current, ConsoleSignInService signIn, CancellationToken ct) =>
            signIn.RegenerateRecoveryCodesAsync(current.Id, request.CurrentPassword, request.TotpCode, ct));

        security.MapPost("authenticator/reset", async (ConsoleSecretRequest request, CurrentUser current, ConsoleSignInService signIn, CancellationToken ct) =>
        {
            await signIn.ResetAuthenticatorAsync(current.Id, request.CurrentPassword, request.TotpCode, ct);
            return Results.NoContent();
        });
    }
}
