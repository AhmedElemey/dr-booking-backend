using System.Net;
using System.Net.Http.Json;

namespace Moonlight.Tests;

// The end-to-end shape of the hour limit against the real framework limiter, which keeps its own real-time window and
// cannot be moved by a test clock. It is here, outside the per-PR run, because it needs five real minutes of spacing:
// run it from the "Rate limit hour window" workflow when the limiter or the header changes.
[Trait("Category", "Slow")]
public class RateLimitHourWindowSlowTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task The_hour_limit_says_how_long_is_left_in_the_hour()
    {
        // The factory raises the shipped limits so unrelated tests do not trip them, so the hour cap has to be set here
        // for the sixth request to be the one the hour limit refuses.
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["RateLimits:OtpPerPhonePerMinute"] = "10",
            ["RateLimits:OtpPerPhonePerHour"] = "5",
        });
        var client = factory.CreateClient();
        var phone = TestWorld.NewPhone();

        for (var i = 0; i < 6; i++)
        {
            if (i > 0)
            {
                // Real time for the limiter's own window, and the test clock for ours: the factory's clock is frozen, so
                // without this the recorded window would look brand new every time and the answer would be a full hour.
                await Task.Delay(TimeSpan.FromSeconds(61));
                factory.Clock.Advance(TimeSpan.FromSeconds(61));
            }

            using var response = await client.PostAsJsonAsync("/api/v1/auth/otp/request", new { phone });
            if (i < 5)
            {
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                continue;
            }

            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.True(response.Headers.TryGetValues("Retry-After", out var values), "no Retry-After header");
            var seconds = int.Parse(values!.Single(), System.Globalization.CultureInfo.InvariantCulture);
            // Five gaps of 61 seconds, so about 305 seconds of the hour have gone: our own window has to say roughly
            // 3295. A range this tight also fails if the answer falls back to the framework's full hour (3600) or to
            // the minute window (60).
            Assert.InRange(seconds, 3200, 3400);
        }
    }
}
