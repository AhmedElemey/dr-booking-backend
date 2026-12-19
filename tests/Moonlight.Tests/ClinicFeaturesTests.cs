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

    // The chart follows the clinic's specialty (Ahmed, Dec 19, 2026): a clinic that already has it keeps it, a new clinic
    // starts without it, and its first dentist opens it.
    [Fact]
    public async Task A_clinic_that_already_has_the_chart_keeps_it_and_a_new_clinic_follows_its_first_doctor()
    {
        // The clinic this test runs in has a dentist and no switch of its own: it keeps the chart it has today.
        Assert.True(Assert.Single((await ClinicAdmin.GetAsync(Route)).Body.EnumerateArray()).GetProperty("enabled").GetBoolean());

        var platform = await World.LoginAsync(await World.NewAdminAsync());
        var created = await platform.PostAsync("/api/v1/admin/clinics", new
        {
            nameAr = "عيادة جديدة",
            nameEn = "New Clinic " + Guid.NewGuid().ToString("N")[..6],
            addressAr = "عنوان",
            addressEn = "Address",
            city = "Tanta",
            phone = "+2040" + Random.Shared.Next(1000000, 9999999),
        });
        Assert.Equal(201, created.StatusCode);
        var newClinicId = created.Id;
        var newClinic = await World.WithDbAsync(d => d.Clinics.FindAsync(newClinicId).AsTask());
        var newAdmin = await World.LoginAsync(await World.NewStaffAsync(newClinic!, isAdmin: true));

        // A clinic with no dentist does not have the chart.
        Assert.False(Assert.Single((await newAdmin.GetAsync(Route)).Body.EnumerateArray()).GetProperty("enabled").GetBoolean());

        // Its first dentist opens it.
        var dentist = await platform.PostAsync($"/api/v1/admin/clinics/{newClinicId}/users", new
        {
            // An Egyptian mobile carries ten digits after +20, so the random tail is eight of them.
            phone = "+2010" + Random.Shared.Next(10000000, 99999999),
            fullName = "دكتور أسنان",
            role = "Doctor",
            nameAr = "د. أسنان",
            nameEn = "Dr. Dentist",
            specialtyId = ReferenceData.GeneralDentistryId,
        });
        Assert.Equal(201, dentist.StatusCode);

        Assert.True(Assert.Single((await newAdmin.GetAsync(Route)).Body.EnumerateArray()).GetProperty("enabled").GetBoolean());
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
