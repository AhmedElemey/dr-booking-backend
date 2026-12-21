using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 11 of the clinic plan: the clinic owner opens and closes the dental parts for his own clinic, and the platform keeps
// its own control on top.
public class ClinicFeaturesTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Route = "/api/v1/dashboard/clinic/features";

    /// <summary>This clinic's dental keys are three, so a row is picked by its key rather than by being the only one.</summary>
    private static JsonElement RowOf(Resp response, string key) =>
        Assert.Single(response.Body.EnumerateArray().Where(f => f.GetProperty("key").GetString() == key));

    private static bool EnabledOf(Resp response, string key) => RowOf(response, key).GetProperty("enabled").GetBoolean();

    private static bool PinnedOf(Resp response, string key) => RowOf(response, key).GetProperty("pinned").GetBoolean();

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
        Assert.False(EnabledOf(closed, "dentalChart"));

        var opened = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });

        Assert.Equal(200, opened.StatusCode);
        Assert.True(EnabledOf(opened, "dentalChart"));
        var read = await ClinicAdmin.GetAsync(Route);
        Assert.True(EnabledOf(read, "dentalChart"));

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
        Assert.True(EnabledOf(await ClinicAdmin.GetAsync(Route), "dentalChart"));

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
        Assert.False(EnabledOf(await newAdmin.GetAsync(Route), "dentalChart"));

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

        Assert.True(EnabledOf(await newAdmin.GetAsync(Route), "dentalChart"));
    }

    [Fact]
    public async Task Reception_cannot_open_or_close_the_clinics_switches()
    {
        // The class shares one database, so the check is that this refused attempt changed nothing, not a fixed value.
        var before = EnabledOf(await ClinicAdmin.GetAsync(Route), "dentalChart");
        var response = await Staff.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });

        Assert.Equal(403, response.StatusCode);
        Assert.Equal(before, EnabledOf(await ClinicAdmin.GetAsync(Route), "dentalChart"));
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
        Assert.False(EnabledOf(closed, "dentalChart"));

        var refused = await Staff.GetAsync(chart);
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
        Assert.Equal(FeatureKeys.DentalChart, refused["feature"].GetString());
        Assert.Equal(403, (await Staff.PostAsync(chart, new { tooth = 36, condition = "Caries" })).StatusCode);

        await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });

        var entry = await DoctorSession.PostAsync(chart, new { tooth = 36, condition = "Caries" });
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
        Assert.False(EnabledOf(seen, "dentalChart"));
        Assert.True(PinnedOf(seen, "dentalChart"));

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
        var response = await Staff.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });

        Assert.Equal(403, response.StatusCode);
        // The class shares one database, so the check is for this clinic's pinned rows: the refusal wrote none of them.
        Assert.False(await World.WithDbAsync(d => d.ClinicFeatureOverrides.AnyAsync(o => o.ClinicId == Clinic.Id && o.Pinned)));
    }

    // Asking for the value a pinned switch already has is not a change (Ahmed, Dec 19, 2026): the clinic's request goes
    // through, the row keeps its pin, and only a different value is refused.
    [Fact]
    public async Task A_pinned_switch_keeps_its_pin_when_the_clinic_asks_for_the_value_it_already_has()
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());

        // The platform pins the chart open for this clinic.
        var pinned = await admin.PutAsync($"/api/v1/admin/clinics/{Clinic.Id}/features", new
        {
            features = new Dictionary<string, bool?> { ["dentalChart"] = true },
        });
        Assert.Equal(200, pinned.StatusCode);

        // The clinic sends the same value: accepted, and the row is still the platform's.
        var same = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } });

        Assert.Equal(200, same.StatusCode);
        Assert.True(EnabledOf(same, "dentalChart"));
        Assert.True(PinnedOf(same, "dentalChart"));
        Assert.True(await World.WithDbAsync(d => d.ClinicFeatureOverrides
            .AnyAsync(o => o.ClinicId == Clinic.Id && o.Key == "dentalChart" && o.Pinned && o.Enabled)));

        // A different value is still refused, and the row keeps both its value and its pin.
        var other = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["dentalChart"] = false } });

        Assert.Equal(409, other.StatusCode);
        Assert.Equal("FEATURE_LOCKED", other.Code);
        var seen = await ClinicAdmin.GetAsync(Route);
        Assert.True(EnabledOf(seen, "dentalChart"));
        Assert.True(PinnedOf(seen, "dentalChart"));
        Assert.True(await World.WithDbAsync(d => d.ClinicFeatureOverrides
            .AnyAsync(o => o.ClinicId == Clinic.Id && o.Key == "dentalChart" && o.Pinned && o.Enabled)));

        // The class shares one database, so the pin this test set is lifted before it ends.
        await admin.PutAsync($"/api/v1/admin/clinics/{Clinic.Id}/features", new
        {
            features = new Dictionary<string, bool?> { ["dentalChart"] = null },
        });
    }

    [Fact]
    public async Task A_platform_switch_is_not_the_clinics_to_change()
    {
        var response = await ClinicAdmin.PutAsync(Route, new { features = new Dictionary<string, bool?> { ["onlinePayments"] = true } });

        Assert.Equal(400, response.StatusCode);
        Assert.False(await World.WithDbAsync(d => d.ClinicFeatureOverrides.AnyAsync(o => o.Key == "onlinePayments")));
    }
}
