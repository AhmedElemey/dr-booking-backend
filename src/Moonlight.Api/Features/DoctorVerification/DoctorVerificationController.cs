using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Api.Features.DoctorVerification;

/// <summary>
/// One doctor's papers, from the clinic's side: what he last sent here, whether the badge is right now, sending the
/// syndicate number and the card photo, and reading the card back with a token. The doctor sends his own, the clinic
/// admin sends any doctor's on his team, and reception is refused.
/// </summary>
[ApiController]
[Route("api/v1/dashboard/doctors/{id:guid}/verification")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.DoctorVerification)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DoctorVerificationController(DoctorVerificationService verifications) : ControllerBase
{
    /// <summary>
    /// The doctor's verification as this clinic sees it: the last submission sent from here (or <c>none</c>), its state,
    /// the console's reason when it was refused, and whether the badge is right now. Reception is refused.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(DoctorVerificationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<DoctorVerificationDto> Get(Guid id, CancellationToken ct) => verifications.StateAsync(id, ct);

    /// <summary>
    /// Send the doctor's syndicate number and a photo of his card (multipart fields <c>syndicateNumber</c> and
    /// <c>file</c>; jpeg, png or webp, at most 5 MB). The submission waits for the console, and one pending submission
    /// per doctor is accepted.
    /// </summary>
    [HttpPut]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(DoctorVerificationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<DoctorVerificationDto> Submit(
        Guid id,
        [FromForm] string? syndicateNumber,
        IFormFile? file,
        CancellationToken ct) =>
        verifications.SubmitAsync(id, syndicateNumber, file, ct);

    /// <summary>The card photo, streamed with the bearer token. There is no public path to it.</summary>
    [HttpGet("card")]
    [Produces("image/jpeg", "image/png", "image/webp")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Card(Guid id, CancellationToken ct)
    {
        var card = await verifications.OpenCardAsync(id, ct);
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(card.Content, card.ContentType);
    }
}
