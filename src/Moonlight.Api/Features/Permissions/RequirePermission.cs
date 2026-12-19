using Microsoft.AspNetCore.Mvc.Filters;

using Moonlight.Api.Common;

namespace Moonlight.Api.Features.Permissions;

/// <summary>
/// Guards one dashboard endpoint with one permission of the clinic's own matrix. The rule is the server's, not the
/// screen's: a member the matrix does not allow is refused here whatever the dashboard draws, and a member it does allow
/// gets in through the same rule. The caller's role gate stays where it is; this runs after it.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class RequirePermissionAttribute(string permission) : Attribute, IFilterFactory
{
    public string Permission { get; } = permission;

    public bool IsReusable => false;

    public IFilterMetadata CreateInstance(IServiceProvider serviceProvider) =>
        new RequirePermissionFilter(Permission, serviceProvider.GetRequiredService<PermissionService>());
}

public sealed class RequirePermissionFilter(string permission, PermissionService permissions) : IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        // The role gate answers a caller with no token or the wrong role before this filter runs; what is left here is
        // the clinic's own matrix.
        if (context.HttpContext.User.Identity?.IsAuthenticated != true)
        {
            return;
        }

        if (!await permissions.HasAsync(permission, context.HttpContext.RequestAborted))
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }
    }
}
