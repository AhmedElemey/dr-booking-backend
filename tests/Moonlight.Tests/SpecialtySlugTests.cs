using Microsoft.EntityFrameworkCore;

namespace Moonlight.Tests;

// A specialty's public address (F13.1): one slug per specialty, unique, and it does not move when the name does, so a
// page that has been printed or indexed keeps working.
public class SpecialtySlugTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<List<string?>> SlugsAsync()
    {
        var response = await World.Anonymous().GetAsync("/api/v1/specialties");
        Assert.Equal(200, response.StatusCode);
        return response.Body.EnumerateArray().Select(s => s.GetProperty("slug").GetString()).ToList();
    }

    [Fact]
    public async Task Every_specialty_answers_with_a_unique_slug()
    {
        var slugs = await SlugsAsync();

        Assert.NotEmpty(slugs);
        Assert.All(slugs, slug => Assert.False(string.IsNullOrWhiteSpace(slug)));
        Assert.Equal(slugs.Count, slugs.Distinct().Count());
    }

    [Fact]
    public async Task A_specialty_keeps_its_slug_when_its_name_changes()
    {
        var before = await SlugsAsync();

        await World.WithDbAsync(async d =>
        {
            var specialty = await d.Specialties.FirstAsync(s => s.Slug == "general-dentistry");
            specialty.NameEn = "General Dental Care";
            await d.SaveChangesAsync();
            return true;
        });

        var after = await SlugsAsync();
        Assert.Equal(before, after);
        Assert.Contains("general-dentistry", after);
    }

    [Fact]
    public async Task No_row_is_left_without_a_slug()
    {
        var missing = await World.WithDbAsync<int>(async d => await d.Specialties.CountAsync(s => s.Slug == ""));

        Assert.Equal(0, missing);
    }
}
