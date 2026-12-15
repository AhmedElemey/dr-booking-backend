using Microsoft.AspNetCore.Authorization;

using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Auth;

/// <summary>
/// The admin screens of a clinic are open to a member whose membership carries <c>IsClinicAdmin</c>, whatever role that
/// membership has: the doctor who owns his clinic administers it too. The check reads the membership row on every request,
/// never the token, so taking the flag away ends the access on the next call instead of when the token expires.
/// </summary>
public static class ClinicAdminPolicy
{
    public const string Name = "ClinicAdmin";
}

public sealed class ClinicAdminRequirement : IAuthorizationRequirement;

public sealed class ClinicAdminHandler(MoonlightDbContext db) : AuthorizationHandler<ClinicAdminRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ClinicAdminRequirement requirement)
    {
        var principal = context.User;
        if (principal.Identity?.IsAuthenticated != true)
        {
            return;
        }

        if (!Enum.TryParse<UserRole>(principal.FindFirst("role")?.Value, out var role)
            || role is not (UserRole.Doctor or UserRole.ClinicStaff))
        {
            return;
        }

        if (!Guid.TryParse(principal.FindFirst("sub")?.Value, out var userId)
            || !Guid.TryParse(principal.FindFirst("clinicId")?.Value, out var clinicId))
        {
            return;
        }

        var ct = (context.Resource as HttpContext)?.RequestAborted ?? CancellationToken.None;
        if (await db.IsClinicAdminAsync(userId, clinicId, ct))
        {
            context.Succeed(requirement);
        }
    }
}
