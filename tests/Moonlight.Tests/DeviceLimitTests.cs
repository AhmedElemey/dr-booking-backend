using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// An account keeps the devices it actually uses, and nothing older keeps receiving its notifications.
public sealed class DeviceLimitFixture : IAsyncLifetime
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

public class DeviceLimitTests(DeviceLimitFixture fixture) : IClassFixture<DeviceLimitFixture>
{
    private const int Cap = 5;

    [Fact]
    public async Task Registering_more_devices_than_the_cap_keeps_the_newest_and_drops_the_oldest()
    {
        var patient = await fixture.World.NewPatientAsync();
        var userId = patient.User!.Id;

        for (var i = 0; i < Cap + 1; i++)
        {
            var response = await patient.PutAsync("/api/v1/me/device-tokens", new { token = $"device-{i}", platform = "android" });
            Assert.Equal(200, response.StatusCode);
            // One registration per minute, so the order is the order they arrived in.
            fixture.Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        var tokens = await fixture.World.WithDbAsync(db => Task.FromResult(
            db.DeviceTokens.Where(t => t.UserId == userId).OrderBy(t => t.LastSeenAt).Select(t => t.FcmToken).ToList()));

        Assert.Equal(Cap, tokens.Count);
        Assert.DoesNotContain("device-0", tokens);
        Assert.Contains($"device-{Cap}", tokens);
    }

    [Fact]
    public async Task A_token_that_is_already_registered_does_not_use_up_a_place()
    {
        var patient = await fixture.World.NewPatientAsync();
        var userId = patient.User!.Id;

        await patient.PutAsync("/api/v1/me/device-tokens", new { token = "same-phone", platform = "ios" });
        fixture.Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await patient.PutAsync("/api/v1/me/device-tokens", new { token = "same-phone", platform = "ios" });

        var count = await fixture.World.WithDbAsync(db => Task.FromResult(
            db.DeviceTokens.Count(t => t.UserId == userId)));

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task A_device_that_registers_again_is_not_dropped_by_the_next_new_device()
    {
        // The app registers its token every time it opens, so a phone in daily use is often the oldest row. Dropping by
        // first-seen time would delete the phone the person is holding and keep ones that never came back.
        var patient = await fixture.World.NewPatientAsync();
        var userId = patient.User!.Id;

        await patient.PutAsync("/api/v1/me/device-tokens", new { token = "oldest-phone", platform = "android" });
        fixture.Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < Cap - 1; i++)
        {
            await patient.PutAsync("/api/v1/me/device-tokens", new { token = $"device-{i}", platform = "android" });
            fixture.Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        // The oldest registration comes back: the app opened on that phone.
        await patient.PutAsync("/api/v1/me/device-tokens", new { token = "oldest-phone", platform = "android" });
        fixture.Factory.Clock.Advance(TimeSpan.FromMinutes(1));

        // One more device pushes the account over the cap.
        var response = await patient.PutAsync("/api/v1/me/device-tokens", new { token = "brand-new", platform = "android" });
        Assert.Equal(200, response.StatusCode);

        var tokens = await fixture.World.WithDbAsync(db => Task.FromResult(
            db.DeviceTokens.Where(t => t.UserId == userId).OrderBy(t => t.LastSeenAt).Select(t => t.FcmToken).ToList()));

        Assert.Equal(Cap, tokens.Count);
        Assert.Contains("oldest-phone", tokens);
        Assert.Contains("brand-new", tokens);
        // The one that had been silent longest is the one that went.
        Assert.DoesNotContain("device-0", tokens);
    }
}
