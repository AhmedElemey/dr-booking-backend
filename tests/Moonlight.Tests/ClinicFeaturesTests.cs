using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Features.Flags;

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

    // The dental chart itself follows the clinic's switch, not only patientRecords: the clinic closes it and the chart
    // endpoints answer 403, and the clinic opens it and the same call goes through.
    [Fact]
    public async Task The_chart_answers_403_while_the_clinic_has_it_off_and_opens_from_the_clinics_own_switch()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var userId = patient.User!.Id;
        var chart = $"/api/v1/dashboard/patients/{userId}/chart";

        Assert.Equal(200, (await Staff.GetAsync(chart)).StatusCode);

        var closed = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = false } });
        Assert.Equal(200, closed.StatusCode);
        Assert.False(Assert.Single(closed.Body.EnumerateArray()).GetProperty("enabled").GetBoolean());

        var refused = await Staff.GetAsync(chart);
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
        Assert.Equal(FeatureKeys.DentalChart, refused["feature"].GetString());
        Assert.Equal(403, (await Staff.PostAsync(chart, new { tooth = 36, condition = "Caries" })).StatusCode);

        await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });

        var entry = await Staff.PostAsync(chart, new { tooth = 36, condition = "Caries" });
        Assert.Equal(201, entry.StatusCode);
        Assert.Equal(1, (await Staff.GetAsync(chart))["entries"].GetArrayLength());
    }

    // The console's close is the platform's, not the clinic's: the clinic reads it, cannot reopen it, and the chart stays
    // closed until the platform lets go.
    [Fact]
    public async Task The_platform_closes_the_chart_and_the_clinic_cannot_reopen_it()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var chart = $"/api/v1/dashboard/patients/{patient.User!.Id}/chart";
        var admin = await World.LoginAsync(await World.NewAdminAsync());

        var closed = await admin.PutAsync($"/api/v1/admin/clinics/{Clinic.Id}/features", new
        {
            features = new Dictionary<string, bool?> { ["dentalChart"] = false },
        });
        Assert.Equal(200, closed.StatusCode);

        var seen = await ClinicAdmin.GetAsync(Route);
        var shown = Assert.Single(seen.Body.EnumerateArray());
        Assert.False(shown.GetProperty("enabled").GetBoolean());
        Assert.True(shown.GetProperty("pinned").GetBoolean());

        var reopen = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });
        Assert.Equal(409, reopen.StatusCode);
        Assert.Equal("FEATURE_LOCKED", reopen.Code);
        Assert.Equal(403, (await Staff.GetAsync(chart)).StatusCode);

        // The platform lets go, and the clinic's own switch answers again.
        await admin.PutAsync($"/api/v1/admin/clinics/{Clinic.Id}/features", new
        {
            features = new Dictionary<string, bool?> { ["dentalChart"] = null },
        });

        Assert.Equal(200, (await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } })).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync(chart)).StatusCode);
    }

    [Fact]
    public async Task A_platform_switch_is_not_the_clinics_to_change()
    {
        var response = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["onlinePayments"] = true } });

        Assert.Equal(400, response.StatusCode);
        Assert.False(await World.WithDbAsync(d => d.ClinicFeatureOverrides.AnyAsync()));
    }
}
