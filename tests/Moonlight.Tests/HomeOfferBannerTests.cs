using System.Net.Http.Headers;
using System.Text.Json;

using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The offer's banner is the picture on top of the offer card: the console uploads it, the app and the site read it from the
// same public path as the doctor photos, and clearing it puts the plain card back.
public class HomeOfferBannerTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private static readonly byte[] Png =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
    ];

    private async Task<Session> ConsoleAsync() => await World.LoginAsync(await World.NewAdminAsync());

    private async Task<Guid> OfferIdAsync(Session console, string code)
    {
        var list = await console.GetAsync("/api/v1/console/offers?pageSize=100");
        return list.Body.GetProperty("items").EnumerateArray()
            .Single(o => o.GetProperty("code").GetString() == code)
            .GetProperty("id").GetGuid();
    }

    private static async Task<Resp> UploadAsync(Session session, string url, byte[] bytes, string fileName, string contentType = "image/png")
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(part, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        using var response = await session.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        return new Resp(response.StatusCode, json);
    }

    [Fact]
    public async Task The_console_gives_an_offer_a_banner_and_the_public_path_serves_it()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("BANNER");
        var console = await ConsoleAsync();
        var offerId = await OfferIdAsync(console, "BANNER");

        var uploaded = await UploadAsync(console, $"/api/v1/console/offers/{offerId}/banner", Png, "banner.png");
        Assert.Equal(200, uploaded.StatusCode);
        var url = uploaded.Body.GetProperty("bannerUrl").GetString()!;
        Assert.Contains("/offers/", url);

        // The app and the site draw the banner from the same public path the doctor photos use.
        var image = await World.Anonymous().Client.GetAsync(url);
        Assert.Equal(System.Net.HttpStatusCode.OK, image.StatusCode);
        Assert.Equal(Png, await image.Content.ReadAsByteArrayAsync());

        var row = (await console.GetAsync("/api/v1/console/offers?pageSize=100")).Body.GetProperty("items").EnumerateArray()
            .Single(o => o.GetProperty("code").GetString() == "BANNER");
        Assert.Equal(url, row.GetProperty("bannerUrl").GetString());
    }

    [Fact]
    public async Task Clearing_the_banner_puts_the_plain_card_back()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("CLEARED");
        var console = await ConsoleAsync();
        var offerId = await OfferIdAsync(console, "CLEARED");
        var url = (await UploadAsync(console, $"/api/v1/console/offers/{offerId}/banner", Png, "banner.png"))
            .Body.GetProperty("bannerUrl").GetString()!;

        var cleared = await console.DeleteAsync($"/api/v1/console/offers/{offerId}/banner");
        Assert.Equal(200, cleared.StatusCode);
        Assert.Equal(JsonValueKind.Null, cleared.Body.GetProperty("bannerUrl").ValueKind);

        // The file goes with it, so nothing is left behind in storage.
        Assert.Equal(404, (int)(await World.Anonymous().Client.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Something_that_is_not_an_image_is_refused()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("NOTIMAGE");
        var console = await ConsoleAsync();
        var offerId = await OfferIdAsync(console, "NOTIMAGE");

        var refused = await UploadAsync(
            console,
            $"/api/v1/console/offers/{offerId}/banner",
            "this is not a picture"u8.ToArray(),
            "notes.txt",
            "text/plain");

        Assert.Equal(400, refused.StatusCode);
    }
}
