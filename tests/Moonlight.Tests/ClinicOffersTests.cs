using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The clinic's side of the home screen's offers: it asks for one of its own coupons to appear there and reads the console's
// answer. Asking never puts an offer on the home screen; only the console's approval does.
public class ClinicOffersTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private async Task<Session> ConsoleAsync() => await World.LoginAsync(await World.NewAdminAsync());

    private async Task<Guid> OfferIdAsync(string code)
    {
        var console = await ConsoleAsync();
        var list = await console.GetAsync("/api/v1/console/offers?pageSize=100");
        return list.Body.GetProperty("items").EnumerateArray()
            .Single(o => o.GetProperty("code").GetString() == code)
            .GetProperty("id").GetGuid();
    }

    private async Task<System.Text.Json.JsonElement> ClinicOfferAsync(string code)
    {
        var list = await ClinicAdmin.GetAsync("/api/v1/dashboard/offers");
        return list.Body.EnumerateArray().Single(o => o.GetProperty("code").GetString() == code);
    }

    private async Task<List<string>> HomeCodesAsync() =>
        (await World.Anonymous().GetAsync("/api/v1/promotions/home", "en")).Body.EnumerateArray()
            .Select(p => p.GetProperty("code").GetString()!).ToList();

    [Fact]
    public async Task The_clinic_asks_and_the_offer_waits_for_the_console()
    {
        Enable(FeatureKeys.Promotions);
        var couponId = await NewCouponAsync("ASKING");

        // A new coupon is published, so it has a pending row; the clinic's request keeps it in the queue.
        var asked = await ClinicAdmin.PostAsync($"/api/v1/dashboard/offers/{couponId}/request-home");
        Assert.Equal(200, asked.StatusCode);
        Assert.Equal("Pending", asked.Body.GetProperty("homeState").GetString());
        Assert.DoesNotContain("ASKING", await HomeCodesAsync());

        // Asking twice is not an error: the offer is already waiting.
        var again = await ClinicAdmin.PostAsync($"/api/v1/dashboard/offers/{couponId}/request-home");
        Assert.Equal(200, again.StatusCode);
        Assert.Equal("Pending", again.Body.GetProperty("homeState").GetString());
    }

    [Fact]
    public async Task The_console_reason_reaches_the_clinic_and_asking_again_clears_it()
    {
        Enable(FeatureKeys.Promotions);
        var couponId = await NewCouponAsync("REFUSED");
        var offerId = await OfferIdAsync("REFUSED");
        var console = await ConsoleAsync();

        // Hiding needs a reason, because the clinic cannot guess it.
        var noReason = await console.PostAsync($"/api/v1/console/offers/{offerId}/hide", new { note = "  " });
        Assert.Equal(400, noReason.StatusCode);

        var hidden = await console.PostAsync($"/api/v1/console/offers/{offerId}/hide", new { note = "The photo is too small to read." });
        Assert.Equal(200, hidden.StatusCode);

        var seen = await ClinicOfferAsync("REFUSED");
        Assert.Equal("Hidden", seen.GetProperty("homeState").GetString());
        Assert.Equal("The photo is too small to read.", seen.GetProperty("decisionNote").GetString());

        // The clinic fixes it and asks again: the offer goes back in the queue without the old reason.
        var asked = await ClinicAdmin.PostAsync($"/api/v1/dashboard/offers/{couponId}/request-home");
        Assert.Equal(200, asked.StatusCode);
        Assert.Equal("Pending", asked.Body.GetProperty("homeState").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, asked.Body.GetProperty("decisionNote").ValueKind);
    }

    [Fact]
    public async Task An_approved_offer_loses_the_old_reason()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("APPROVED");
        var offerId = await OfferIdAsync("APPROVED");
        var console = await ConsoleAsync();
        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/offers/{offerId}/hide", new { note = "Not this week." })).StatusCode);

        var approved = await console.PostAsync($"/api/v1/console/offers/{offerId}/approve");
        Assert.Equal(200, approved.StatusCode);

        var seen = await ClinicOfferAsync("APPROVED");
        Assert.Equal("Approved", seen.GetProperty("homeState").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, seen.GetProperty("decisionNote").ValueKind);
        Assert.Contains("APPROVED", await HomeCodesAsync());
    }

    [Fact]
    public async Task A_coupon_the_clinic_kept_private_cannot_be_asked_for()
    {
        Enable(FeatureKeys.Promotions);
        var couponId = await NewCouponAsync("PRIVATE", tweak: b => b["isPublic"] = false);

        var asked = await ClinicAdmin.PostAsync($"/api/v1/dashboard/offers/{couponId}/request-home");
        Assert.Equal(400, asked.StatusCode);
    }
}
