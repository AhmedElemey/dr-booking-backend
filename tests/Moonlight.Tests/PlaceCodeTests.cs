namespace Moonlight.Tests;

// A governorate's stable key in the place list (F13.2): a public page addresses a governorate by it, so it has to be in
// the answer the website already reads, and it has to be the seed's own key rather than a translated name.
public class PlaceCodeTests(PostgresFixture db) : Phase2TestBase(db)
{
    [Fact]
    public async Task Every_governorate_answers_with_its_stable_code()
    {
        var response = await World.Anonymous().GetAsync("/api/v1/places");

        Assert.Equal(200, response.StatusCode);
        var codes = response.Body.EnumerateArray().Select(g => g.GetProperty("code").GetString()).ToList();
        Assert.NotEmpty(codes);
        Assert.All(codes, code => Assert.False(string.IsNullOrWhiteSpace(code)));
        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.Contains("cairo", codes);
    }
}
