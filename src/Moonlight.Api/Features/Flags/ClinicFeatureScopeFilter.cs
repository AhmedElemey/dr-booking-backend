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
        // Fail closed: a clinic role whose token carries no clinic is refused. Serving it with the scope unset would
        // read every clinic's rows, which is the one thing the filters exist to prevent.
        else if (current.IsAuthenticated && current.Role is UserRole.Doctor or UserRole.ClinicStaff)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        using var scope = features.UseClinic(current.ClinicId);
        await next();
    }
}
