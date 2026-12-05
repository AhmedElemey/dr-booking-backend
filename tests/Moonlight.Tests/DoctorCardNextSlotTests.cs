using System.Text.Json;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// The doctor card carries the nearest slot a patient could book, so a list needs one request instead of one per card.
public sealed class DoctorCardNextSlotFixture : IAsyncLifetime
{
    private readonly PostgresFixture _db = new();

    public MoonlightApiFactory Factory { get; private set; } = null!;

    public TestWorld World { get; private set; } = null!;

    public Clinic Cairo { get; private set; } = null!;

    public Doctor Amr { get; private set; } = null!;

    public Doctor Sara { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        Factory = new MoonlightApiFactory(_db.ConnectionString);
        World = new TestWorld(Factory);
        Cairo = await World.NewClinicAsync("Cairo Clinic");
        Amr = await World.NewDoctorAsync(Cairo, "Amr Hassan");
        Sara = await World.NewDoctorAsync(Cairo, "Sara Mahmoud");
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _db.DisposeAsync();
    }
}

public class DoctorCardNextSlotTests(DoctorCardNextSlotFixture fixture) : IClassFixture<DoctorCardNextSlotFixture>
{
    [Fact]
    public async Task The_card_carries_the_earliest_open_slot_after_the_lead_time()
    {
        await fixture.World.NewSlotAsync(fixture.Amr, TimeSpan.FromHours(2), status: SlotStatus.Reserved);
        var later = await fixture.World.NewSlotAsync(fixture.Amr, TimeSpan.FromHours(6));
        var sooner = await fixture.World.NewSlotAsync(fixture.Amr, TimeSpan.FromHours(4));

        var card = await CardAsync(fixture.Amr);

        Assert.Equal(sooner.StartsAt.ToUniversalTime(), card.GetProperty("nextAvailableAt").GetDateTime().ToUniversalTime());
        Assert.NotEqual(later.StartsAt.ToUniversalTime(), card.GetProperty("nextAvailableAt").GetDateTime().ToUniversalTime());
    }

    [Fact]
    public async Task A_doctor_with_no_open_slot_answers_null()
    {
        await fixture.World.NewSlotAsync(fixture.Sara, TimeSpan.FromHours(3), status: SlotStatus.Blocked);

        var card = await CardAsync(fixture.Sara);

        Assert.Equal(JsonValueKind.Null, card.GetProperty("nextAvailableAt").ValueKind);
    }

    private async Task<JsonElement> CardAsync(Doctor doctor)
    {
        var response = await fixture.World.Anonymous().GetAsync($"/api/v1/doctors?q={Uri.EscapeDataString(doctor.NameEn)}", "en");
        Assert.Equal(200, response.StatusCode);
        var cards = response.Body.GetProperty("items").EnumerateArray().ToList();
        var card = cards.Single(c => c.GetProperty("id").GetGuid() == doctor.Id);
        return card;
    }
}
