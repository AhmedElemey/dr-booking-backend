using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The console's routes are minimal APIs, which do not share the MVC JSON settings. An enum that travels as a number reads
// as nothing to the console's screens, which compare against the names.
public class ConsoleJsonTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private async Task<Session> ConsoleAsync() => await World.LoginAsync(await World.NewAdminAsync());

    [Fact]
    public async Task The_console_offers_list_speaks_the_names_of_its_enums()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("JSONNAMES");
        var console = await ConsoleAsync();

        var row = (await console.GetAsync("/api/v1/console/offers?pageSize=100")).Body.GetProperty("items").EnumerateArray()
            .Single(o => o.GetProperty("code").GetString() == "JSONNAMES");

        // The Offers page compares state against 'Pending' | 'Approved' | 'Hidden' and the discount against 'Percent' | 'Fixed'.
        Assert.Equal("Pending", row.GetProperty("state").GetString());
        Assert.Equal("Percent", row.GetProperty("discountType").GetString());
    }
}
