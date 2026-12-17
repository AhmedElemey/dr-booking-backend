using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The home screen's offers are the console's call: a clinic's public coupon works in booking the moment it is made, but it
// only reaches the home screen after the console approves it, in the console's order and inside its display window.
public class HomeOffersTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private async Task<Session> ConsoleAsync() => await World.LoginAsync(await World.NewAdminAsync());

    private async Task<List<string>> HomeCodesAsync() =>
        (await World.Anonymous().GetAsync("/api/v1/promotions/home", "en")).Body.EnumerateArray()
            .Select(p => p.GetProperty("code").GetString()!).ToList();

    private async Task<List<string>> ClinicCodesAsync() =>
        (await World.Anonymous().GetAsync("/api/v1/promotions", "en")).Body.EnumerateArray()
            .Select(p => p.GetProperty("code").GetString()!).ToList();

    private async Task<Guid> OfferIdAsync(string code)
    {
        var console = await ConsoleAsync();
        var list = await console.GetAsync("/api/v1/console/offers?pageSize=100");
        return list.Body.GetProperty("items").EnumerateArray()
            .Single(o => o.GetProperty("code").GetString() == code)
            .GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task A_new_offer_waits_for_approval_and_its_coupon_works_before_it()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("WAITING1");

        // Not on the home screen, but the clinic's own list still shows it and the code works in booking.
        Assert.DoesNotContain("WAITING1", await HomeCodesAsync());
        Assert.Contains("WAITING1", await ClinicCodesAsync());

        var patient = await World.NewPatientAsync();
        var validate = await patient.PostAsync("/api/v1/coupons/validate", new { code = "WAITING1", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.True(validate["valid"].GetBoolean());

        var offerId = await OfferIdAsync("WAITING1");
        var console = await ConsoleAsync();
        var approved = await console.PostAsync($"/api/v1/console/offers/{offerId}/approve");
        Assert.Equal(200, approved.StatusCode);

        Assert.Contains("WAITING1", await HomeCodesAsync());

        // The decision is in the console's audit trail, like a feature switch.
        var actions = await World.WithDbAsync(async d => await d.ConsoleAuditEntries
            .Where(a => a.ClinicId == Clinic.Id)
            .Select(a => a.Action)
            .ToListAsync());
        Assert.Contains("offer.approved", actions);
    }

    [Fact]
    public async Task The_console_order_is_the_home_order()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("SECOND");
        await NewCouponAsync("FIRST");
        var console = await ConsoleAsync();
        var second = await OfferIdAsync("SECOND");
        var first = await OfferIdAsync("FIRST");

        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{second}/approve")).StatusCode);
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{first}/approve")).StatusCode);
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{first}/order", new { sortOrder = 10 })).StatusCode);
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{second}/order", new { sortOrder = 20 })).StatusCode);

        Assert.Equal(["FIRST", "SECOND"], (await HomeCodesAsync()).Where(c => c is "FIRST" or "SECOND").ToList());
    }

    [Fact]
    public async Task An_offer_outside_its_display_window_is_off_the_home_screen_and_its_coupon_still_works()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("WINDOWED");
        var offerId = await OfferIdAsync("WINDOWED");
        var console = await ConsoleAsync();
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/approve")).StatusCode);

        var now = Factory.Clock.UtcNow;
        var past = await console.PutAsync($"/api/v1/console/offers/{offerId}/period", new
        {
            startsAt = now.AddDays(-10),
            endsAt = now.AddDays(-1),
        });
        Assert.Equal(200, past.StatusCode);
        Assert.DoesNotContain("WINDOWED", await HomeCodesAsync());

        var future = await console.PutAsync($"/api/v1/console/offers/{offerId}/period", new
        {
            startsAt = now.AddDays(1),
            endsAt = (DateTime?)null,
        });
        Assert.Equal(200, future.StatusCode);
        Assert.DoesNotContain("WINDOWED", await HomeCodesAsync());

        var open = await console.PutAsync($"/api/v1/console/offers/{offerId}/period", new
        {
            startsAt = now.AddDays(-1),
            endsAt = (DateTime?)null,
        });
        Assert.Equal(200, open.StatusCode);
        Assert.Contains("WINDOWED", await HomeCodesAsync());

        // The display window never touches what the code is worth.
        var patient = await World.NewPatientAsync();
        var validate = await patient.PostAsync("/api/v1/coupons/validate", new { code = "WINDOWED", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.True(validate["valid"].GetBoolean());
    }

    [Fact]
    public async Task Hiding_an_offer_takes_it_off_the_home_screen_and_leaves_the_coupon_alone()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("HIDEABLE");
        var offerId = await OfferIdAsync("HIDEABLE");
        var console = await ConsoleAsync();
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/approve")).StatusCode);
        Assert.Contains("HIDEABLE", await HomeCodesAsync());

        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/hide", new { note = "Not this week." })).StatusCode);
        Assert.DoesNotContain("HIDEABLE", await HomeCodesAsync());
        Assert.Contains("HIDEABLE", await ClinicCodesAsync());

        var patient = await World.NewPatientAsync();
        var validate = await patient.PostAsync("/api/v1/coupons/validate", new { code = "HIDEABLE", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.True(validate["valid"].GetBoolean());
    }

    [Fact]
    public async Task A_clinic_admin_cannot_decide_what_the_home_screen_shows()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("NOTMINE");
        var offerId = await OfferIdAsync("NOTMINE");

        // The clinic admin's own session, which is not a console session: the console routes refuse it (401 on the
        // console's own scheme, which the clinic token is not part of).
        var refused = await ClinicAdmin.PostAsync($"/api/v1/console/offers/{offerId}/approve");
        Assert.True(refused.StatusCode is 401 or 403);

        var list = await ClinicAdmin.GetAsync("/api/v1/console/offers");
        Assert.True(list.StatusCode is 401 or 403);

        Assert.DoesNotContain("NOTMINE", await HomeCodesAsync());
    }

    private Task<Dictionary<string, object?>> CouponBodyAsync(string code, decimal value, string? validTo = null) =>
        Task.FromResult<Dictionary<string, object?>>(new()
        {
            ["code"] = code,
            ["titleAr"] = "خصم",
            ["titleEn"] = "Discount",
            ["discountType"] = "Percent",
            ["value"] = value,
            ["validFrom"] = Today(Now).AddDays(-1).ToString("yyyy-MM-dd"),
            ["validTo"] = validTo ?? Today(Now).AddDays(30).ToString("yyyy-MM-dd"),
            ["perPatientLimit"] = 1,
            ["isPublic"] = true,
            ["isActive"] = true,
        });

    [Fact]
    public async Task Editing_what_an_approved_offer_says_sends_it_back_for_approval()
    {
        Enable(FeatureKeys.Promotions);
        var couponId = await NewCouponAsync("EDITABLE", value: 10);
        var offerId = await OfferIdAsync("EDITABLE");
        var console = await ConsoleAsync();
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/approve")).StatusCode);
        Assert.Contains("EDITABLE", await HomeCodesAsync());

        // A different discount is a different offer, so the console has to see it again.
        var changed = await ClinicAdmin.PutAsync($"/api/v1/dashboard/coupons/{couponId}", await CouponBodyAsync("EDITABLE", 25));
        Assert.Equal(200, changed.StatusCode);
        Assert.DoesNotContain("EDITABLE", await HomeCodesAsync());

        // The same offer with a later end date is still the offer the console approved.
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/approve")).StatusCode);
        var extended = await ClinicAdmin.PutAsync(
            $"/api/v1/dashboard/coupons/{couponId}",
            await CouponBodyAsync("EDITABLE", 25, Today(Now).AddDays(60).ToString("yyyy-MM-dd")));
        Assert.Equal(200, extended.StatusCode);
        Assert.Contains("EDITABLE", await HomeCodesAsync());
    }

    [Fact]
    public async Task A_first_approval_puts_the_offer_at_the_end_of_the_section()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("FIRSTONE");
        var first = await OfferIdAsync("FIRSTONE");
        var console = await ConsoleAsync();
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{first}/approve")).StatusCode);

        await NewCouponAsync("LATERONE");
        var later = await OfferIdAsync("LATERONE");
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{later}/approve")).StatusCode);

        // The one approved second follows the one already on the screen instead of jumping above it.
        Assert.Equal(
            ["FIRSTONE", "LATERONE"],
            (await HomeCodesAsync()).Where(c => c is "FIRSTONE" or "LATERONE").ToList());
    }
}
