using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The clinic's public link and its QR (F2.1): one string, `https://{Website:Domain}/c/{slug}`, and the same string drawn
// as a PNG and an SVG. A deployment still carrying the placeholder domain is refused, because a code printed against it
// would be wasted paper on a clinic's wall.
public class ClinicLinkTests(PostgresFixture db) : Phase2TestBase(db, new Dictionary<string, string?>
{
    ["ClinicConfig:Path"] = LinkConfigPath,
})
{
    private const string Link = "/api/v1/dashboard/clinic/link";

    private static readonly string LinkConfigPath = TestClinicConfig.Write("drbooking.test", qrCode: false);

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
public class ClinicLinkPlaceholderDomainTests(PostgresFixture db) : Phase2TestBase(db, new Dictionary<string, string?>
{
    ["ClinicConfig:Path"] = PlaceholderConfigPath,
})
{
    private static readonly string PlaceholderConfigPath = TestClinicConfig.Write("drbooking.example", qrCode: true);

    [Fact]
    public async Task The_placeholder_domain_is_a_409_with_its_own_code()
    {
        var link = await Staff.GetAsync("/api/v1/dashboard/clinic/link");
        var qr = await Staff.Client.GetAsync("/api/v1/dashboard/clinic/link/qr.png");

        Assert.Equal(409, link.StatusCode);
        Assert.Equal("WEBSITE_DOMAIN_NOT_SET", link.Code);
        Assert.Equal(HttpStatusCode.Conflict, qr.StatusCode);
    }
}

/// <summary>The repo's own clinic.config.json with the website domain and the QR switch set the way a test needs them.</summary>
internal static class TestClinicConfig
{
    public static string Write(string domain, bool qrCode)
    {
        var root = FindRepoRoot();
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "clinic.config.json")))!.AsObject();
        json["website"]!["domain"] = domain;
        json["features"]!["clinicQrCode"] = qrCode;
        json["logo"] = Path.Combine(root, json["logo"]!.GetValue<string>());
        var dir = Path.Combine(Path.GetTempPath(), $"moonlight-test-link-{domain}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "clinic.config.json");
        File.WriteAllText(path, json.ToJsonString(), Encoding.UTF8);
        return path;
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "clinic.config.json")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("clinic.config.json not found above the test binaries.");
    }
}
