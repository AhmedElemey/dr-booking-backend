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

    [Fact]
    public async Task The_public_place_list_is_the_platform_list_in_the_callers_language()
    {
        var anonymous = World.Anonymous();

        var arabic = await anonymous.GetAsync("/api/v1/places", "ar");
        Assert.Equal(200, arabic.StatusCode);
        var governorates = arabic.Body.EnumerateArray().ToList();
        Assert.Equal(27, governorates.Count);
        var dakahlia = governorates.First(governorate => governorate.GetProperty("name").GetString() == "الدقهلية");
        Assert.Contains(dakahlia.GetProperty("cities").EnumerateArray(), city => city.GetProperty("name").GetString() == "المنصورة");

        var english = await anonymous.GetAsync("/api/v1/places", "en");
        var mansoura = english.Body.EnumerateArray()
            .First(governorate => governorate.GetProperty("name").GetString() == "Dakahlia")
            .GetProperty("cities").EnumerateArray()
            .First(city => city.GetProperty("name").GetString() == "Mansoura");
        Assert.NotEqual(Guid.Empty, mansoura.GetProperty("id").GetGuid());
        // Both names travel with the row: the site labels the list in Arabic and still filters by the English value the
        // clinic's own columns hold.
        Assert.Equal("المنصورة", mansoura.GetProperty("nameAr").GetString());
        Assert.Equal("Mansoura", mansoura.GetProperty("nameEn").GetString());
    }

    [Fact]
    public async Task A_patient_sets_their_place_and_it_stays_on_their_account()
    {
        var patient = await World.NewPatientAsync();
        var places = await patient.GetAsync("/api/v1/places", "en");
        var dakahlia = places.Body.EnumerateArray().First(governorate => governorate.GetProperty("name").GetString() == "Dakahlia");
        var governorateId = dakahlia.GetProperty("id").GetGuid();
        var cityId = dakahlia.GetProperty("cities").EnumerateArray()
            .First(city => city.GetProperty("name").GetString() == "Mansoura").GetProperty("id").GetGuid();

        var saved = await patient.PutAsync("/api/v1/me", new { governorateId, cityId });
        Assert.Equal(200, saved.StatusCode);
        Assert.Equal(cityId, saved.Body.GetProperty("cityId").GetGuid());

        var reloaded = await patient.GetAsync("/api/v1/me");
        Assert.Equal(governorateId, reloaded.Body.GetProperty("governorateId").GetGuid());
        Assert.Equal(cityId, reloaded.Body.GetProperty("cityId").GetGuid());

        // A patient who moves away can take the place back off.
        var cleared = await patient.PutAsync("/api/v1/me", new { clearPlace = true });
        Assert.Equal(200, cleared.StatusCode);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, cleared.Body.GetProperty("cityId").ValueKind);
    }

    [Fact]
    public async Task The_patients_own_city_comes_first_and_the_rest_is_still_listed()
    {
        var near = await World.NewClinicAsync("Near Clinic");
        var far = await World.NewClinicAsync("Far Clinic");
        await World.NewDoctorAsync(near, "Near Doctor");
        await World.NewDoctorAsync(far, "Far Doctor");

        var place = await World.WithDbAsync(async db =>
        {
            var mansoura = await db.Cities.AsNoTracking().FirstAsync(c => c.NameEn == "Mansoura");
            var cairo = await db.Cities.AsNoTracking().FirstAsync(c => c.NameEn == "Cairo");
            var nearClinic = await db.Clinics.FirstAsync(c => c.Id == near.Id);
            nearClinic.GovernorateId = mansoura.GovernorateId;
            nearClinic.CityId = mansoura.Id;
            var farClinic = await db.Clinics.FirstAsync(c => c.Id == far.Id);
            farClinic.GovernorateId = cairo.GovernorateId;
            farClinic.CityId = cairo.Id;
            await db.SaveChangesAsync();
            return new { CityId = mansoura.Id, GovernorateId = mansoura.GovernorateId };
        });

        var anonymous = World.Anonymous();

        // Their own city first, and the clinic in Cairo is still on the list behind it.
        var nearFirst = await anonymous.GetAsync($"/api/v1/doctors?nearCityId={place.CityId}", "en");
        Assert.Equal(200, nearFirst.StatusCode);
        var clinics = nearFirst["items"].EnumerateArray().Select(item => item.GetProperty("clinic").GetProperty("id").GetGuid()).ToList();
        Assert.Equal(near.Id, clinics[0]);
        Assert.Contains(far.Id, clinics);

        // No place, no reordering: the list stays alphabetical, which is what everyone without a saved place sees.
        var plain = await anonymous.GetAsync("/api/v1/doctors", "en");
        var names = plain["items"].EnumerateArray().Select(item => item.GetProperty("name").GetString()).ToList();
        Assert.Equal(names.OrderBy(name => name, StringComparer.Ordinal).ToList(), names);
    }

    [Fact]
    public async Task The_owner_moves_the_clinic_to_a_city_from_the_platform_list()
    {
        var clinic = await World.NewClinicAsync("Place Clinic");
        var admin = await World.NewStaffAsync(clinic, isAdmin: true);
        var session = await World.LoginAsync(admin);

        var places = await session.GetAsync("/api/v1/places", "en");
        var dakahlia = places.Body.EnumerateArray().First(governorate => governorate.GetProperty("name").GetString() == "Dakahlia");
        var mansoura = dakahlia.GetProperty("cities").EnumerateArray()
            .First(city => city.GetProperty("name").GetString() == "Mansoura");

        var saved = await session.PutAsync("/api/v1/dashboard/clinic", new
        {
            nameAr = "عيادة اختبار",
            nameEn = "Place Clinic",
            addressAr = "شارع",
            addressEn = "Street",
            phone = "+20221234567",
            governorateId = dakahlia.GetProperty("id").GetGuid(),
            cityId = mansoura.GetProperty("id").GetGuid(),
        });
        Assert.Equal(200, saved.StatusCode);

        var stored = await World.WithDbAsync(db => db.Clinics.AsNoTracking().FirstAsync(c => c.Id == clinic.Id));
        Assert.Equal("Mansoura", stored.City);
        Assert.Equal("Dakahlia", stored.Region);
        Assert.Equal(mansoura.GetProperty("id").GetGuid(), stored.CityId);
    }
}
