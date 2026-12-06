using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Flags;

public sealed record FeaturesDto(IReadOnlyDictionary<string, bool> Features, string Source, DateTime UpdatedAt);

[ApiController]
[Route("api/v1/features")]
[AllowAnonymous]
[Produces(MediaTypeNames.Application.Json)]
public class FeaturesController(FeatureService features, MoonlightDbContext db, CurrentUser caller) : ControllerBase
{
    /// <summary>Feature switches in effect for this clinic. <c>source</c> is <c>override</c> (the platform admin set at least one switch for this clinic), <c>console</c> (live), <c>cache</c> (last copy from the console, loaded after a restart) or <c>defaults</c> (clinic.config.json). Never cached: every answer carries <c>Cache-Control: no-store</c>.</summary>
    /// <remarks>Pass <c>clinicId</c> to see the switches as that clinic has them (the platform admin's overrides apply). A signed-in patient gets the switches of the clinic that last saw them: a patient belongs to no clinic, and the deployment value would hide a switch their own clinic turned on. Without either, a single-clinic deployment answers for its only clinic.</remarks>
    [HttpGet]
    [ProducesResponseType(typeof(FeaturesDto), StatusCodes.Status200OK)]
    public async Task<FeaturesDto> Get(Guid? clinicId = null, CancellationToken ct = default)
    {
        var snapshot = features.Current;
        // Nothing may keep this answer and hand it to a different caller. The endpoint is cheap, and a shared cache that
        // keys only on the URL serves the anonymous defaults to a signed-in caller asking for the same URL, which is how
        // a clinic's own switches went missing. no-store on every answer leaves no copy anywhere.
        Response.Headers.CacheControl = "no-store";
        var clinic = clinicId ?? await PatientsClinicAsync(ct);
        return new FeaturesDto(features.EffectiveFor(clinic), features.SourceFor(clinic), snapshot.UpdatedAt);
    }

    private async Task<Guid?> PatientsClinicAsync(CancellationToken ct)
    {
        if (!caller.IsAuthenticated || caller.Role != UserRole.Patient)
        {
            return null;
        }

        return await PatientClinic.OfAsync(db, caller.Id, ct);
    }
}
