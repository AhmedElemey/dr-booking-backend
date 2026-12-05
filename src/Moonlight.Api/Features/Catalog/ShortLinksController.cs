using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;

namespace Moonlight.Api.Features.Catalog;

/// <summary>
/// The platform's short links: /c/{clinic} and /d/{doctor} are what a clinic prints and puts in a QR code, and they
/// answer 302 to the website's page for that clinic or doctor. An unknown slug is a 404 here, so a wrong printed link
/// does not bounce the patient to the website's own error page.
/// </summary>
[ApiController]
[AllowAnonymous]
public class ShortLinksController(CatalogService catalog, ClinicConfig platform) : ControllerBase
{
    /// <summary>/c/{slug}: the clinic's page on the website.</summary>
    [HttpGet("/c/{slug}")]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Clinic(string slug, CancellationToken ct)
    {
        await catalog.GetClinicAsync(slug, ct);
        return Redirect(Website("clinics", slug));
    }

    /// <summary>/d/{slug}: the doctor's page on the website.</summary>
    [HttpGet("/d/{slug}")]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Doctor(string slug, CancellationToken ct)
    {
        if (!await catalog.DoctorIsVisibleAsync(slug, ct))
        {
            throw ApiException.NotFound();
        }

        return Redirect(Website("doctors", slug));
    }

    // The website serves the Arabic patient pages under /ar; the clinic and doctor pages are the platform's, not a clinic build.
    private string Website(string section, string slug) => $"https://{platform.Website.Domain.TrimEnd('/')}/ar/{section}/{Uri.EscapeDataString(slug)}";
}
