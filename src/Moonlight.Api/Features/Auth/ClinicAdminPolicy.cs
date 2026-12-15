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

/// <summary>
/// Endpoints that were open to every staff member before the admin flag meant anything, and that a doctor who owns the
/// clinic must reach as well: any ClinicStaff passes as it always did, and a Doctor passes only when his membership
/// carries <c>IsClinicAdmin</c>. Nothing that worked yesterday stops working today.
/// </summary>
public static class ClinicAdminOrStaffPolicy
{
    public const string Name = "ClinicAdminOrStaff";
}

public sealed class ClinicAdminOrStaffRequirement : IAuthorizationRequirement;

/// <summary>
/// The same rule for the two endpoints that also take the console's token: a platform admin passes on the console scheme,
/// any staff member passes as before, and a doctor passes when his membership carries <c>IsClinicAdmin</c>.
/// </summary>
public static class ClinicStaffOrAdminOrPlatformPolicy
{
    public const string Name = "ClinicStaffOrAdminOrPlatform";
}

public sealed class ClinicStaffOrAdminOrPlatformRequirement : IAuthorizationRequirement;

public sealed class ClinicStaffOrAdminOrPlatformHandler(MoonlightDbContext db) : AuthorizationHandler<ClinicStaffOrAdminOrPlatformRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ClinicStaffOrAdminOrPlatformRequirement requirement)
    {
        var principal = context.User;
        if (principal.Identity?.IsAuthenticated != true
            || !Enum.TryParse<UserRole>(principal.FindFirst("role")?.Value, out var role))
        {
            return;
        }

        if (role is UserRole.PlatformAdmin or UserRole.ClinicStaff)
        {
            context.Succeed(requirement);
            return;
        }

        if (role != UserRole.Doctor
            || !Guid.TryParse(principal.FindFirst("sub")?.Value, out var userId)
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

public sealed class ClinicAdminOrStaffHandler(MoonlightDbContext db) : AuthorizationHandler<ClinicAdminOrStaffRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ClinicAdminOrStaffRequirement requirement)
    {
        var principal = context.User;
        if (principal.Identity?.IsAuthenticated != true
            || !Enum.TryParse<UserRole>(principal.FindFirst("role")?.Value, out var role))
        {
            return;
        }

        if (role == UserRole.ClinicStaff)
        {
            context.Succeed(requirement);
            return;
        }

        if (role != UserRole.Doctor
            || !Guid.TryParse(principal.FindFirst("sub")?.Value, out var userId)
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
