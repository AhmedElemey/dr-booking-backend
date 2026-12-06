using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Moonlight.Api.Features.Flags;

public sealed record FeaturesDto(IReadOnlyDictionary<string, bool> Features, string Source, DateTime UpdatedAt);

[ApiController]
[Route("api/v1/features")]
[AllowAnonymous]
[Produces(MediaTypeNames.Application.Json)]
public class FeaturesController(FeatureService features) : ControllerBase
{
    /// <summary>Feature switches in effect for this clinic. <c>source</c> is <c>override</c> (the platform admin set at least one switch for this clinic), <c>console</c> (live), <c>cache</c> (last copy from the console, loaded after a restart) or <c>defaults</c> (clinic.config.json). Never cached: every answer carries <c>Cache-Control: no-store</c>.</summary>
    /// <remarks>Pass <c>clinicId</c> to see the switches as that clinic has them (the platform admin's overrides apply). Without it a single-clinic deployment answers for its only clinic.</remarks>
    [HttpGet]
    [ProducesResponseType(typeof(FeaturesDto), StatusCodes.Status200OK)]
    public FeaturesDto Get(Guid? clinicId = null)
    {
        var current = features.Current;
        // Nothing may keep this answer and hand it to a different caller. The endpoint is cheap, and a shared cache that
        // keys only on the URL serves the anonymous defaults to a signed-in caller asking for the same URL, which is how
        // a clinic's own switches went missing. no-store on every answer leaves no copy anywhere.
        Response.Headers.CacheControl = "no-store";
        return new FeaturesDto(features.EffectiveFor(clinicId), features.SourceFor(clinicId), current.UpdatedAt);
    }
}
