using Microsoft.AspNetCore.Mvc.Filters;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;

namespace Moonlight.Api.Features.Flags;

/// <summary>Staff and doctor tokens carry a clinicId claim: every feature check in their request answers for that clinic.</summary>
public sealed class ClinicFeatureScopeFilter(FeatureService features, CurrentUser current, Infrastructure.ClinicScope clinic) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // A staff or doctor request answers for the clinic in its token, for the feature checks and for every query filter.
        if (current.ClinicId is { } clinicId)
        {
            clinic.Enter(clinicId);
        }
        // The platform admin console works across every clinic, so it says so instead of leaving the scope unset by accident.
        else if (current.IsAuthenticated && current.Role == UserRole.PlatformAdmin)
        {
            clinic.CrossClinic();
        }

        using var scope = features.UseClinic(current.ClinicId);
        await next();
    }
}
