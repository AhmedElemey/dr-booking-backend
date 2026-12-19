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

/// <summary>
/// An action filter, not an authorization filter, and ordered after the feature switch's own filter: a feature that is
/// off answers FEATURE_DISABLED before any permission is asked, which is the rule the switches have followed since
/// Dec 14, 2026 - the switch locks the API, not only the screens. Asking the permission first would answer FORBIDDEN for
/// an endpoint that is switched off, and tell the caller the wrong thing about why they were refused.
/// </summary>
public sealed class RequirePermissionFilter(string permission, PermissionService permissions) : IAsyncActionFilter, IOrderedFilter
{
    /// <summary>After the feature switch (order 0) and after the model-state filter that answers a malformed body.</summary>
    public int Order => 100;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // The role gate answers a caller with no token or the wrong role before this filter runs; what is left here is
        // the clinic's own matrix.
        if (context.HttpContext.User.Identity?.IsAuthenticated == true
            && !await permissions.HasAsync(permission, context.HttpContext.RequestAborted))
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        await next();
    }
}
