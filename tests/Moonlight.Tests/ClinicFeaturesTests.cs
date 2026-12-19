using System.Text.Json;

using Microsoft.EntityFrameworkCore;

namespace Moonlight.Tests;

// Item 11 of the clinic plan: the clinic owner opens and closes the dental parts for his own clinic, and the platform keeps
// its own control on top.
public class ClinicFeaturesTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Route = "/api/v1/dashboard/clinic/features";

    /// <summary>The switch's value in one audit row's JSON, or null when the row is about another key.</summary>
    private static bool? ValueOf(string? json, string key)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return root.GetProperty("key").GetString() == key ? root.GetProperty("enabled").GetBoolean() : null;
    }

    [Fact]
    public async Task The_clinic_owner_opens_the_dental_chart_for_his_clinic()
    {
        // The chart is on by default, so the change worth looking at is the close and then the open again.
        var closed = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = false } });
        Assert.Equal(200, closed.StatusCode);
        Assert.False(Assert.Single(closed.Body.EnumerateArray()).GetProperty("enabled").GetBoolean());

        var opened = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });

        Assert.Equal(200, opened.StatusCode);
        Assert.True(Assert.Single(opened.Body.EnumerateArray()).GetProperty("enabled").GetBoolean());
        var read = await ClinicAdmin.GetAsync(Route);
        Assert.True(Assert.Single(read.Body.EnumerateArray()).GetProperty("enabled").GetBoolean());

        // Every change leaves an audit row with both values; the class shares one database, so the row is looked up by its key.
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking().Where(a => a.Entity == "feature").ToListAsync());
        Assert.Contains(audit, a => a.Action == "changed"
            && ValueOf(a.AfterJson, "dentalChart") == true
            && ValueOf(a.BeforeJson, "dentalChart") == false);
    }

    // The chart follows the clinic's work (Ahmed, Dec 19, 2026): a clinic with a dentist in it has the chart without
    // anyone setting it, and a clinic that does no dentistry does not.
    [Fact]
    public async Task The_chart_starts_on_for_the_clinic_that_works_in_dentistry_and_off_for_another()
    {
        Assert.True(Assert.Single((await ClinicAdmin.GetAsync(Route)).Body.EnumerateArray()).GetProperty("enabled").GetBoolean());

        var other = await World.NewClinicAsync();
        var otherAdmin = await World.LoginAsync(await World.NewStaffAsync(other, isAdmin: true));

        var read = await otherAdmin.GetAsync(Route);
        Assert.False(Assert.Single(read.Body.EnumerateArray()).GetProperty("enabled").GetBoolean());

        // And a clinic that does not work in dentistry can still open it for itself.
        await otherAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });
        Assert.True(Assert.Single((await otherAdmin.GetAsync(Route)).Body.EnumerateArray()).GetProperty("enabled").GetBoolean());
        Assert.True(Assert.Single((await ClinicAdmin.GetAsync(Route)).Body.EnumerateArray()).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Reception_cannot_open_or_close_the_clinics_switches()
    {
        var response = await Staff.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });

        Assert.Equal(403, response.StatusCode);
        Assert.False(await World.WithDbAsync(d => d.ClinicFeatureOverrides.AnyAsync()));
    }

    [Fact]
    public async Task A_platform_switch_is_not_the_clinics_to_change()
    {
        var response = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["onlinePayments"] = true } });

        Assert.Equal(400, response.StatusCode);
        Assert.False(await World.WithDbAsync(d => d.ClinicFeatureOverrides.AnyAsync()));
    }
}
