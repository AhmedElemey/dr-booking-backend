using System.Net;

using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The clinic's public link and its QR (F2.1): one string, `https://{Website:Domain}/c/{slug}`, and the same string drawn
// as a PNG and an SVG. A deployment still carrying the placeholder domain is refused, because a code printed against it
// would be wasted paper on a clinic's wall.
//
// The domain is the deployment's, so the tests replace the one the host loaded instead of pointing at a second config
// file: a config file has to carry the logo and the schema next to it, and a test that trips that check fails the whole
// host rather than one assertion.
public class ClinicLinkTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Link = "/api/v1/dashboard/clinic/link";

    protected override Action<IServiceCollection>? ConfigureServices =>
        services => services.AddSingleton(TestClinicConfig.WithDomain("drbooking.test"));

    [Fact]
    public async Task The_switch_off_is_refused()
    {
        var response = await Staff.GetAsync(Link);

        Assert.Equal(403, response.StatusCode);
    }

    [Fact]
    public async Task The_link_is_the_platforms_short_link_on_the_websites_own_domain()
    {
        Enable(FeatureKeys.ClinicQrCode);

        var response = await Staff.GetAsync(Link);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal($"https://drbooking.test/c/{Clinic.Slug}", response["url"].GetString());
        Assert.Equal(Clinic.Slug, response["slug"].GetString());
    }

    [Fact]
    public async Task The_qr_is_drawn_from_that_same_link()
    {
        Enable(FeatureKeys.ClinicQrCode);

        var png = await Staff.Client.GetAsync($"{Link}/qr.png");
        var svg = await Staff.Client.GetAsync($"{Link}/qr.svg");

        Assert.Equal(HttpStatusCode.OK, png.StatusCode);
        Assert.Equal("image/png", png.Content.Headers.ContentType?.MediaType);
        // A real PNG, not an empty body: the signature, and a picture big enough to hold a URL.
        var pngBytes = await png.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, pngBytes[..4]);
        Assert.True(pngBytes.Length > 500);

        Assert.Equal(HttpStatusCode.OK, svg.StatusCode);
        Assert.Equal("image/svg+xml", svg.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("<svg", (await svg.Content.ReadAsStringAsync()).TrimStart());
    }

    [Fact]
    public async Task An_anonymous_caller_gets_no_link()
    {
        var response = await World.Anonymous().GetAsync(Link);

        Assert.Equal(401, response.StatusCode);
    }
}

// The deployment's placeholder domain: the endpoint says so instead of handing out a link nobody can print.
public class ClinicLinkPlaceholderDomainTests(PostgresFixture db) : Phase2TestBase(db)
{
    [Fact]
    public async Task The_placeholder_domain_is_a_409_with_its_own_code()
    {
        Enable(FeatureKeys.ClinicQrCode);

        var link = await Staff.GetAsync("/api/v1/dashboard/clinic/link");
        var qr = await Staff.Client.GetAsync("/api/v1/dashboard/clinic/link/qr.png");

        Assert.Equal(409, link.StatusCode);
        Assert.Equal("WEBSITE_DOMAIN_NOT_SET", link.Code);
        Assert.Equal(HttpStatusCode.Conflict, qr.StatusCode);
    }
}

internal static class TestClinicConfig
{
    /// <summary>The config the host loaded, with the deployment's website domain replaced.</summary>
    public static ClinicConfig WithDomain(string domain) =>
        ClinicConfigLoader.LoadFile(RepoPath()) with { Website = new ClinicWebsite(domain) };

    /// <summary>The repo's own clinic.config.json, the one the host loads.</summary>
    public static string RepoPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "clinic.config.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("clinic.config.json not found above the test binaries.");
    }
}
