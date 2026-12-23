using System.Text.Json;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Reports;

namespace Moonlight.Tests;

// F10.4: the bookings report says where the clinic's patients come from. Only the clinic admin reads it, only while the
// referralSource switch is on, and the bookings with no answer are always counted so the rows add up.
public sealed class ReferralReportTests(PostgresFixture db) : Phase2TestBase(db)
{
    private string Range()
    {
        var today = ClinicTime.LocalDate(Now, Cairo);
        return $"from={today:yyyy-MM-dd}&to={today.AddDays(3):yyyy-MM-dd}";
    }

    // Every visit gets its own slot: the same doctor cannot have two slots at the same time.
    private int booked;

    private async Task BookAsync(string? answer)
    {
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        var slot = await SlotAsync(TimeSpan.FromDays(1) + TimeSpan.FromHours(++booked));
        var response = answer is null
            ? await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id })
            : await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, referralSource = answer });
        Assert.Equal(201, response.StatusCode);
    }

    private static bool Absent(JsonElement report) =>
        !report.TryGetProperty("byReferralSource", out var field) || field.ValueKind == JsonValueKind.Null;

    [Fact]
    public async Task The_admin_reads_each_answer_and_the_bookings_with_none()
    {
        Enable(FeatureKeys.Reports);
        Enable(FeatureKeys.ReferralSource);
        await BookAsync("google");
        await BookAsync("google");
        await BookAsync("friend");
        await BookAsync(null);

        var report = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/bookings?{Range()}");

        Assert.Equal(200, report.StatusCode);
        var rows = report["byReferralSource"].EnumerateArray()
            .ToDictionary(r => r.GetProperty("source").GetString()!, r => r.GetProperty("count").GetInt32());
        Assert.Equal(2, rows["google"]);
        Assert.Equal(1, rows["friend"]);
        Assert.Equal(1, rows[ReportService.NotAnswered]);
        Assert.Equal(report["totals"].GetProperty("booked").GetInt32(), rows.Values.Sum());
    }

    [Fact]
    public async Task Nobody_but_the_admin_gets_the_field()
    {
        Enable(FeatureKeys.Reports);
        Enable(FeatureKeys.ReferralSource);
        await BookAsync("google");

        foreach (var session in new[] { Staff, DoctorSession })
        {
            var report = await session.GetAsync($"/api/v1/dashboard/reports/bookings?{Range()}");
            Assert.Equal(200, report.StatusCode);
            Assert.True(Absent(report.Body));
        }
    }

    [Fact]
    public async Task With_the_switch_off_the_admin_gets_no_field_either()
    {
        Enable(FeatureKeys.Reports);
        Disable(FeatureKeys.ReferralSource);
        await BookAsync(null);

        var report = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/bookings?{Range()}");

        Assert.Equal(200, report.StatusCode);
        Assert.True(Absent(report.Body));
    }

    [Fact]
    public async Task The_admins_export_carries_the_answers_and_the_desks_does_not()
    {
        Enable(FeatureKeys.Reports);
        Enable(FeatureKeys.ReferralSource);
        await BookAsync("tiktok");

        var admin = await ClinicAdmin.Client.GetAsync($"/api/v1/dashboard/reports/bookings?{Range()}&format=csv");
        var desk = await Staff.Client.GetAsync($"/api/v1/dashboard/reports/bookings?{Range()}&format=csv");
        var adminText = System.Text.Encoding.UTF8.GetString((await admin.Content.ReadAsByteArrayAsync())[3..]);
        var deskText = System.Text.Encoding.UTF8.GetString((await desk.Content.ReadAsByteArrayAsync())[3..]);

        Assert.Contains("referralSource,booked", adminText);
        Assert.Contains("tiktok,1", adminText);
        Assert.DoesNotContain("referralSource", deskText);
    }
}
