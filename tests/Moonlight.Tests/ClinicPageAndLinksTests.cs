using Microsoft.AspNetCore.Mvc.Testing;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// The platform's clinic page and its short links: /c/{clinic} and /d/{doctor} are what a clinic prints and puts in a
// QR code, and they lead to the website's page for that clinic or doctor.
public class ClinicPageAndLinksTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private MoonlightApiFactory _factory = null!;
    private TestWorld _world = null!;
    private Clinic _clinic = null!;
    private Doctor _doctor = null!;
    private Session _anonymous = null!;

    public async Task InitializeAsync()
    {
        _factory = new MoonlightApiFactory(db.ConnectionString);
        _world = new TestWorld(_factory);
        // Mansoura is in Dakahlia, so the city and the region differ and the search can be told apart from the city filter.
        _clinic = await _world.NewClinicAsync("Smile Care", city: "Mansoura");
        _doctor = await _world.NewDoctorAsync(_clinic, "Amr Hassan");
        _anonymous = _world.Anonymous();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task The_clinic_page_answers_by_its_slug()
    {
        var page = await _anonymous.GetAsync($"/api/v1/clinics/{_clinic.Slug}");

        Assert.Equal(200, page.StatusCode);
        Assert.Equal(_clinic.Slug, page["slug"].GetString());
        Assert.Equal("Mansoura", page["city"].GetString());
        Assert.Equal("Dakahlia", page["region"].GetString());
        Assert.Equal(1, page["doctors"].GetInt32());
    }

    [Fact]
    public async Task The_clinic_page_lists_only_that_clinics_doctors()
    {
        var other = await _world.NewClinicAsync("Bright Smile", city: "Tanta");
        var otherDoctor = await _world.NewDoctorAsync(other, "Sara Adel");

        var page = await _anonymous.GetAsync($"/api/v1/doctors?clinic={_clinic.Slug}");
        Assert.Equal(200, page.StatusCode);
        var slugs = page["items"].EnumerateArray().Select(d => d.GetProperty("slug").GetString()).ToList();
        Assert.Contains(_doctor.Slug, slugs);
        Assert.DoesNotContain(otherDoctor.Slug, slugs);
        Assert.Equal(1, page["totalCount"].GetInt32());
    }

    [Fact]
    public async Task A_clinic_that_is_switched_off_has_no_page()
    {
        var closed = await _world.NewClinicAsync("Closed Clinic", active: false);

        Assert.Equal(404, (await _anonymous.GetAsync($"/api/v1/clinics/{closed.Slug}")).StatusCode);
    }

    [Fact]
    public async Task The_short_links_lead_to_the_website_pages()
    {
        // No redirect is followed here: the answer itself is what the printed link relies on.
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var clinic = await client.GetAsync($"/c/{_clinic.Slug}");
        Assert.Equal(302, (int)clinic.StatusCode);
        Assert.EndsWith($"/ar/clinics/{_clinic.Slug}", clinic.Headers.Location!.ToString());

        using var doctor = await client.GetAsync($"/d/{_doctor.Slug}");
        Assert.Equal(302, (int)doctor.StatusCode);
        Assert.EndsWith($"/ar/doctors/{_doctor.Slug}", doctor.Headers.Location!.ToString());
    }

    [Fact]
    public async Task An_unknown_slug_is_a_404_and_not_a_redirect()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Assert.Equal(404, (int)(await client.GetAsync("/c/no-such-clinic")).StatusCode);
        Assert.Equal(404, (int)(await client.GetAsync("/d/no-such-doctor")).StatusCode);
    }

    [Fact]
    public async Task The_doctor_search_takes_the_region_next_to_the_city()
    {
        var other = await _world.NewClinicAsync("Alex Clinic", city: "Alexandria");
        var sara = await _world.NewDoctorAsync(other, "Sara Mahmoud");

        var byRegion = await _anonymous.GetAsync("/api/v1/doctors?region=Dakahlia");

        Assert.Equal(200, byRegion.StatusCode);
        var ids = byRegion["items"].EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(_doctor.Id, ids);
        Assert.DoesNotContain(sara.Id, ids);
    }

    [Fact]
    public async Task A_new_clinic_gets_its_slug_and_the_governorate_of_its_city()
    {
        var admin = await _world.LoginAsync(await _world.NewAdminAsync());

        var created = await admin.PostAsync("/api/v1/admin/clinics", new
        {
            nameAr = "عيادة جديدة",
            nameEn = "New Clinic",
            addressAr = "عنوان",
            addressEn = "Address",
            city = "Tanta",
            phone = "+20403334444",
        });

        Assert.Equal(201, created.StatusCode);
        Assert.Equal("new-clinic", created["slug"].GetString());
        Assert.Equal("Gharbia", created["region"].GetString());
    }
}
