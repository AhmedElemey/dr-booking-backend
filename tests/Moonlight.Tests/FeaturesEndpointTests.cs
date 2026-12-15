using System.Net;
using System.Text.Json.Nodes;

using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

public sealed class FeaturesEndpointTests : IAsyncLifetime
{
    private readonly PostgresFixture _db = new();
    private MoonlightApiFactory _plain = null!;

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        _plain = new MoonlightApiFactory(_db.ConnectionString);
    }

    public async Task DisposeAsync()
    {
        await _plain.DisposeAsync();
        await _db.DisposeAsync();
    }

    private static string ShippedConfigPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "clinic.config.json");
            if (File.Exists(candidate) && File.Exists(Path.Combine(dir.FullName, "Moonlight.sln")))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }


    [Fact]
    public async Task A_signed_in_clinic_gets_switches_no_shared_cache_may_keep()
    {
        var world = new TestWorld(_plain);
        var session = await world.LoginAsync(await world.NewStaffAsync(await world.NewClinicAsync("Cache Clinic")));

        using var response = await session.Client.GetAsync("/api/v1/features");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.CacheControl!.Public);
        Assert.True(response.Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task Asking_for_one_clinic_by_id_is_not_publicly_cacheable()
    {
        using var client = _plain.CreateClient();

        using var response = await client.GetAsync($"/api/v1/features?clinicId={Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.CacheControl!.Public);
        Assert.True(response.Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task Features_are_never_cached_and_default_to_the_clinic_config()
    {
        using var client = _plain.CreateClient();
        using var response = await client.GetAsync("/api/v1/features");
        var body = await new Session(client).GetAsync("/api/v1/features");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.CacheControl!.Public);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Null(response.Headers.CacheControl!.MaxAge);
        Assert.Equal("defaults", body["source"].GetString());
        Assert.DoesNotContain(body["updatedAt"].GetString()!, "0001");
        var features = body["features"];
        Assert.Equal(FeatureKeys.All.Count, features.EnumerateObject().Count());
        Assert.True(features.GetProperty("mobileApp").GetBoolean());
        Assert.True(features.GetProperty("guestBrowsing").GetBoolean());
        Assert.False(features.GetProperty("smsNotifications").GetBoolean());
    }

    [Fact]
    public async Task Branding_comes_from_the_clinic_config_and_the_logo_is_served()
    {
        using var client = _plain.CreateClient();
        var branding = await new Session(client).GetAsync("/api/v1/branding");

        var shipped = JsonNode.Parse(File.ReadAllText(ShippedConfigPath()))!;
        Assert.Equal(shipped["slug"]!.GetValue<string>(), branding["slug"].GetString());
        Assert.Equal(shipped["name"]!["en"]!.GetValue<string>(), branding["name"].GetProperty("en").GetString());
        Assert.Equal(shipped["name"]!["ar"]!.GetValue<string>(), branding["name"].GetProperty("ar").GetString());
        Assert.Equal(shipped["tagline"]!["en"]!.GetValue<string>(), branding["tagline"].GetProperty("en").GetString());
        Assert.Equal(shipped["tagline"]!["ar"]!.GetValue<string>(), branding["tagline"].GetProperty("ar").GetString());
        Assert.Equal(shipped["colors"]!["primary"]!.GetValue<string>(), branding["colors"].GetProperty("primary").GetString());
        Assert.Equal(shipped["colors"]!["accent"]!.GetValue<string>(), branding["colors"].GetProperty("accent").GetString());
        Assert.Equal(shipped["supportPhone"]!.GetValue<string>(), branding["supportPhone"].GetString());

        using var logo = await client.GetAsync(branding["logoUrl"].GetString());
        Assert.Equal(HttpStatusCode.OK, logo.StatusCode);
        Assert.Equal("image/svg+xml", logo.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<svg", await logo.Content.ReadAsStringAsync());
    }


    // The switches live in one place: the platform default in clinic.config.json and a clinic's own overrides. The console's
    // admin screen and the public endpoint must therefore answer the same effective value for every key of a clinic.
    [Fact]
    public async Task The_admin_screen_and_the_features_endpoint_agree_on_every_switch()
    {
        var world = new TestWorld(_plain);
        var clinic = await world.NewClinicAsync("Agreement Clinic");
        var admin = await world.LoginAsync(await world.NewAdminAsync());

        // One override, so the comparison is not only defaults against defaults.
        var set = await admin.PutAsync($"/api/v1/admin/clinics/{clinic.Id}/features", new { features = new Dictionary<string, bool?> { ["reports"] = false } });
        Assert.Equal(200, set.StatusCode);

        var fromAdmin = await admin.GetAsync($"/api/v1/admin/clinics/{clinic.Id}/features");
        Assert.Equal(200, fromAdmin.StatusCode);

        var publicView = await world.Anonymous().GetAsync($"/api/v1/features?clinicId={clinic.Id}");
        Assert.Equal(200, publicView.StatusCode);
        Assert.Equal("override", publicView["source"].GetString());

        var adminFeatures = fromAdmin["features"];
        var publicFeatures = publicView["features"];
        foreach (var key in publicFeatures.EnumerateObject().Select(p => p.Name))
        {
            Assert.True(adminFeatures.TryGetProperty(key, out var adminValue), $"the admin screen has no {key}");
            Assert.Equal(adminValue.GetProperty("effective").GetBoolean(), publicFeatures.GetProperty(key).GetBoolean());
        }
    }
}
