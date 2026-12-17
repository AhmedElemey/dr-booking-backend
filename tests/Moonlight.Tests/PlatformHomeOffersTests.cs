using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A platform coupon is the platform's own campaign, and the home screen treats it like any other card: it waits for the
// console, it keeps the console's order, and the card says the clinics it reaches instead of naming one clinic.
public class PlatformHomeOffersTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private async Task<Session> ConsoleAsync() => await World.LoginAsync(await World.NewAdminAsync());

    private static Dictionary<string, object?> Body(string code, Action<Dictionary<string, object?>>? tweak = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["titleAr"] = "عرض المنصة",
            ["titleEn"] = "Platform offer",
            ["discountType"] = "Percent",
            ["value"] = 10,
            ["validFrom"] = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1).ToString("yyyy-MM-dd"),
            ["validTo"] = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30).ToString("yyyy-MM-dd"),
            ["perPatientLimit"] = 1,
            ["appliesToAllClinics"] = true,
            ["funding"] = "Platform",
            ["isActive"] = true,
        };
        tweak?.Invoke(body);
        return body;
    }

    private async Task<Session> NewPlatformCouponAsync(string code, Action<Dictionary<string, object?>>? tweak = null)
    {
        var console = await ConsoleAsync();
        var created = await console.PostAsync("/api/v1/console/platform-coupons", Body(code, tweak));
        Assert.True(created.StatusCode == 200, $"POST platform-coupons answered {created.StatusCode}: {created.Body}");
        return console;
    }

    private async Task<List<(string Code, bool Platform, bool AllClinics, int Clinics)>> HomeAsync()
    {
        var body = (await World.Anonymous().GetAsync("/api/v1/promotions/home", "en")).Body;
        return body.EnumerateArray()
            .Select(p => (
                p.GetProperty("code").GetString()!,
                p.GetProperty("platformOffer").GetBoolean(),
                p.GetProperty("appliesToAllClinics").GetBoolean(),
                p.GetProperty("clinicCount").GetInt32()))
            .ToList();
    }

    private async Task<Guid> OfferIdAsync(string code)
    {
        var console = await ConsoleAsync();
        var list = await console.GetAsync("/api/v1/console/offers?pageSize=100");
        return list.Body.GetProperty("items").EnumerateArray()
            .Single(o => o.GetProperty("code").GetString() == code)
            .GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task A_platform_coupon_waits_for_the_console_and_then_says_which_clinics_it_reaches()
    {
        Enable(FeatureKeys.Promotions);
        var console = await NewPlatformCouponAsync("PLATFORMHOME");

        // It is on the console's list as a platform row with no clinic, and it is not on the home screen yet.
        var row = (await console.GetAsync("/api/v1/console/offers?pageSize=100")).Body.GetProperty("items").EnumerateArray()
            .Single(o => o.GetProperty("code").GetString() == "PLATFORMHOME");
        Assert.True(row.GetProperty("platformOffer").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, row.GetProperty("clinicId").ValueKind);
        Assert.Equal("Pending", row.GetProperty("state").GetString());
        Assert.DoesNotContain("PLATFORMHOME", (await HomeAsync()).Select(h => h.Code));

        var offerId = await OfferIdAsync("PLATFORMHOME");
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/approve")).StatusCode);

        var home = (await HomeAsync()).Single(h => h.Code == "PLATFORMHOME");
        // The card is the platform's, for every clinic with promotions on: this isolated database has one.
        Assert.True(home.Platform);
        Assert.True(home.AllClinics);
        Assert.Equal(1, home.Clinics);
    }

    [Fact]
    public async Task An_offer_counts_the_active_clinics_only_and_both_lists_agree()
    {
        Enable(FeatureKeys.Promotions);
        // A clinic the platform has switched off is not a clinic a patient can book at, so no offer reaches it and no
        // offer counts it.
        await World.NewClinicAsync("Second clinic");
        await World.NewClinicAsync("Closed clinic", active: false);

        var console = await NewPlatformCouponAsync("ACTIVECOUNT");
        var offerId = await OfferIdAsync("ACTIVECOUNT");
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/approve")).StatusCode);

        // The campaign names every clinic; two of the three are active, so the card says two.
        var home = (await HomeAsync()).Single(h => h.Code == "ACTIVECOUNT");
        Assert.True(home.AllClinics);
        Assert.Equal(2, home.Clinics);

        // A campaign that names its clinics counts only the ones still active, even when the console named a stopped one.
        var stopped = await World.NewClinicAsync("Named but stopped", active: false);
        var selected = await NewPlatformCouponAsync("NAMEDSTOPPED", b =>
        {
            b["appliesToAllClinics"] = false;
            b["clinicIds"] = new[] { Clinic.Id, stopped.Id };
        });
        var namedOffer = await OfferIdAsync("NAMEDSTOPPED");
        Assert.Equal(200, (await selected.PostAsync($"/api/v1/console/offers/{namedOffer}/approve")).StatusCode);
        var named = (await HomeAsync()).Single(h => h.Code == "NAMEDSTOPPED");
        Assert.False(named.AllClinics);
        Assert.Equal(1, named.Clinics);

        // A clinic's own offer answers the same number on the home screen and on the public list.
        await NewCouponAsync("SAME1");
        var clinicOffer = await OfferIdAsync("SAME1");
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{clinicOffer}/approve")).StatusCode);
        var onHome = (await HomeAsync()).Single(h => h.Code == "SAME1").Clinics;
        var onList = (await World.Anonymous().GetAsync("/api/v1/promotions", "en")).Body.EnumerateArray()
            .Single(p => p.GetProperty("code").GetString() == "SAME1")
            .GetProperty("clinicCount").GetInt32();
        Assert.Equal(1, onHome);
        Assert.Equal(onHome, onList);
    }

    [Fact]
    public async Task A_platform_coupon_counts_only_the_clinics_it_names()
    {
        Enable(FeatureKeys.Promotions);
        // A second clinic with promotions on, so the count cannot be "every clinic there is".
        await World.NewClinicAsync("Second clinic");

        var console = await NewPlatformCouponAsync("PLATFORMSOME", b =>
        {
            b["appliesToAllClinics"] = false;
            b["clinicIds"] = new[] { Clinic.Id };
        });

        var offerId = await OfferIdAsync("PLATFORMSOME");
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/approve")).StatusCode);

        var home = (await HomeAsync()).Single(h => h.Code == "PLATFORMSOME");
        Assert.True(home.Platform);
        Assert.False(home.AllClinics);
        Assert.Equal(1, home.Clinics);

        // The platform pays for this one, so no clinic's switch can take it off the home screen.
        Disable(FeatureKeys.Promotions);
        var stillThere = (await HomeAsync()).Single(h => h.Code == "PLATFORMSOME");
        Assert.True(stillThere.Platform);
        Assert.Equal(1, stillThere.Clinics);
    }

    [Fact]
    public async Task A_platform_campaign_the_clinic_funds_stays_behind_the_clinics_switch()
    {
        Enable(FeatureKeys.Promotions);
        var console = await NewPlatformCouponAsync("CLINICFUNDS", b =>
        {
            b["appliesToAllClinics"] = false;
            b["clinicIds"] = new[] { Clinic.Id };
            b["funding"] = "Clinic";
        });

        var offerId = await OfferIdAsync("CLINICFUNDS");
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/approve")).StatusCode);
        Assert.Contains("CLINICFUNDS", (await HomeAsync()).Select(h => h.Code));

        // The clinic pays for this discount, so its own switch decides whether the home screen shows it.
        Disable(FeatureKeys.Promotions);
        Assert.Equal(403, (await World.Anonymous().GetAsync("/api/v1/promotions/home", "en")).StatusCode);
    }
}
