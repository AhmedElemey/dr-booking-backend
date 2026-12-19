using Microsoft.EntityFrameworkCore;

namespace Moonlight.Tests;

public sealed class PlacesFixture : IAsyncLifetime
{
    private readonly PostgresFixture _db = new();

    public MoonlightApiFactory Factory { get; private set; } = null!;

    public TestWorld World { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        Factory = new MoonlightApiFactory(_db.ConnectionString);
        World = new TestWorld(Factory);
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _db.DisposeAsync();
    }
}

/// <summary>
/// Item 13: the platform ships all 27 governorates with their cities and markaz, the console adds and corrects them, and
/// a clinic is created from that list instead of from free text.
/// </summary>
public class PlacesTests(PlacesFixture fixture) : IClassFixture<PlacesFixture>
{
    private TestWorld World => fixture.World;

    [Fact]
    public async Task The_seed_ships_every_governorate_with_its_cities_in_both_languages()
    {
        var count = await World.WithDbAsync(async db =>
        {
            var governorates = await db.Governorates.AsNoTracking().ToListAsync();
            Assert.Equal(27, governorates.Count);
            Assert.All(governorates, governorate =>
            {
                Assert.False(string.IsNullOrWhiteSpace(governorate.Code));
                Assert.False(string.IsNullOrWhiteSpace(governorate.NameAr));
                Assert.False(string.IsNullOrWhiteSpace(governorate.NameEn));
            });
            foreach (var governorate in governorates)
            {
                var cities = await db.Cities.AsNoTracking().Where(c => c.GovernorateId == governorate.Id).ToListAsync();
                Assert.NotEmpty(cities);
                Assert.All(cities, city =>
                {
                    Assert.False(string.IsNullOrWhiteSpace(city.NameAr));
                    Assert.False(string.IsNullOrWhiteSpace(city.NameEn));
                });
            }

            return governorates.Count;
        });
        Assert.Equal(27, count);
    }

    [Fact]
    public async Task The_console_adds_a_city_and_the_forms_are_offered_it_afterwards()
    {
        var admin = await World.NewAdminAsync();
        var console = await World.ConsoleSessionAsync(admin.Phone);
        var places = await console.GetAsync("/api/v1/console/places");
        Assert.Equal(200, places.StatusCode);
        var governorateId = places.Body.GetProperty("governorates")[0].GetProperty("id").GetGuid();

        var created = await console.PostAsync(
            "/api/v1/console/places/cities",
            new { governorateId, nameAr = "مدينة اختبار", nameEn = "Test Town" });
        Assert.Equal(201, created.StatusCode);

        var again = await console.GetAsync($"/api/v1/console/places/{governorateId}");
        Assert.Contains(again.Body.GetProperty("cities").EnumerateArray(), city => city.GetProperty("nameEn").GetString() == "Test Town");
    }

    [Fact]
    public async Task A_clinic_is_created_from_the_place_list()
    {
        var admin = await World.NewAdminAsync();
        var console = await World.ConsoleSessionAsync(admin.Phone);
        var places = await console.GetAsync("/api/v1/console/places");
        var dakahlia = places.Body.GetProperty("governorates").EnumerateArray()
            .First(governorate => governorate.GetProperty("nameEn").GetString() == "Dakahlia");
        var mansoura = dakahlia.GetProperty("cities").EnumerateArray()
            .First(city => city.GetProperty("nameEn").GetString() == "Mansoura");

        var created = await console.PostAsync("/api/v1/console/clinics", new
        {
            nameAr = "عيادة المنصورة",
            nameEn = "Mansoura Clinic",
            addressAr = "شارع الجمهورية",
            addressEn = "Gomhoria Street",
            phone = "0502222222",
            governorateId = dakahlia.GetProperty("id").GetGuid(),
            cityId = mansoura.GetProperty("id").GetGuid(),
        });
        Assert.Equal(201, created.StatusCode);

        var clinic = await World.WithDbAsync(db => db.Clinics.AsNoTracking().FirstAsync(c => c.Id == created.Id));
        Assert.Equal("Mansoura", clinic.City);
        Assert.Equal("Dakahlia", clinic.Region);
        Assert.Equal(mansoura.GetProperty("id").GetGuid(), clinic.CityId);
        Assert.Equal(dakahlia.GetProperty("id").GetGuid(), clinic.GovernorateId);
    }

    [Fact]
    public async Task A_city_that_is_not_in_the_named_governorate_is_refused()
    {
        var admin = await World.NewAdminAsync();
        var console = await World.ConsoleSessionAsync(admin.Phone);
        var places = await console.GetAsync("/api/v1/console/places");
        var cairo = places.Body.GetProperty("governorates").EnumerateArray()
            .First(governorate => governorate.GetProperty("nameEn").GetString() == "Cairo");
        var alexandria = places.Body.GetProperty("governorates").EnumerateArray()
            .First(governorate => governorate.GetProperty("nameEn").GetString() == "Alexandria");
        var alexandriaCity = alexandria.GetProperty("cities").EnumerateArray().First();

        var refused = await console.PostAsync("/api/v1/console/clinics", new
        {
            nameAr = "عيادة غلط",
            nameEn = "Wrong Place Clinic",
            addressAr = "شارع",
            addressEn = "Street",
            phone = "0502222223",
            governorateId = cairo.GetProperty("id").GetGuid(),
            cityId = alexandriaCity.GetProperty("id").GetGuid(),
        });
        Assert.Equal(400, refused.StatusCode);
    }
}
