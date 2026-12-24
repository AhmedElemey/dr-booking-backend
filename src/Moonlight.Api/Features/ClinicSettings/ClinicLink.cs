using System.Net.Mime;
using System.Text;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;

using QRCoder;

namespace Moonlight.Api.Features.ClinicSettings;

/// <summary>The clinic's public link: what it prints, what the QR carries, and the slug both are built from.</summary>
public sealed record ClinicLinkDto(string Url, string Slug);

/// <summary>
/// The clinic's own link and the QR code that carries it (Ahmed, Dec 22, 2026). Both are built from one string, so the
/// printed code and the copied link can never disagree, and the code is drawn on the server rather than by a website the
/// clinic's desk may not be able to reach.
/// </summary>
public sealed class ClinicLinkService(DashboardScope scope, ClinicConfig platform)
{
    /// <summary>
    /// The domain a clinic may print. The deployment ships a placeholder, and a code printed against it would be wasted
    /// paper on a clinic's wall, so it is refused instead of answered.
    /// </summary>
    public const string PlaceholderDomain = "drbooking.example";

    /// <summary>The clinic's public link: <c>https://{Website:Domain}/c/{slug}</c>, the short link the backend already serves.</summary>
    public async Task<ClinicLinkDto> LinkAsync(CancellationToken ct)
    {
        var clinic = await scope.RequireClinicAsync(ct);
        return new ClinicLinkDto(Url(clinic), clinic.Slug);
    }

    /// <summary>The same link as a PNG, for printing on paper.</summary>
    public async Task<byte[]> PngAsync(CancellationToken ct)
    {
        var clinic = await scope.RequireClinicAsync(ct);
        return Png(Url(clinic));
    }

    /// <summary>The same link as an SVG, for a screen or a designer's sheet.</summary>
    public async Task<string> SvgAsync(CancellationToken ct)
    {
        var clinic = await scope.RequireClinicAsync(ct);
        return Svg(Url(clinic));
    }

    /// <summary>The printed link. A clinic whose deployment still carries the placeholder domain is refused, not answered.</summary>
    private string Url(Clinic clinic)
    {
        var domain = platform.Website.Domain.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(domain) || string.Equals(domain, PlaceholderDomain, StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(
                ErrorCodes.WebsiteDomainNotSet,
                "The website's own domain is not set for this deployment yet, so a printed link would not work.",
                "لم يُضبط نطاق الموقع لهذه النسخة بعد، لذلك لن يعمل الرابط المطبوع.");
        }

        return $"https://{domain}/c/{Uri.EscapeDataString(clinic.Slug)}";
    }

    // High error correction (Q) and no logo: a code on a clinic's wall gets printed small, stuck on a counter and
    // photographed at an angle, and a logo in the middle is the first thing that stops it reading.
    private static byte[] Png(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
        return new PngByteQRCode(data).GetGraphic(10);
    }

    private static string Svg(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
        return new SvgQRCode(data).GetGraphic(10);
    }
}

[ApiController]
[Route("api/v1/dashboard/clinic/link")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.ClinicQrCode)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardClinicLinkController(ClinicLinkService links) : ControllerBase
{
    /// <summary>
    /// The clinic's public link. Read-only and open to anyone who can open the clinic's own page: the link is printed on
    /// the clinic's door anyway. 409 WEBSITE_DOMAIN_NOT_SET while the deployment still carries the placeholder domain.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(ClinicLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<ClinicLinkDto> Link(CancellationToken ct) => links.LinkAsync(ct);

    /// <summary>The same link as a PNG, for printing.</summary>
    [HttpGet("qr.png")]
    [Produces("image/png")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Png(CancellationToken ct) => File(await links.PngAsync(ct), "image/png");

    /// <summary>The same link as an SVG, for a screen or a print sheet.</summary>
    [HttpGet("qr.svg")]
    [Produces("image/svg+xml")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Svg(CancellationToken ct) =>
        File(Encoding.UTF8.GetBytes(await links.SvgAsync(ct)), "image/svg+xml");
}
