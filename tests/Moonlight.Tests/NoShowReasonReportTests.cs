using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Reports;

namespace Moonlight.Tests;

// The bookings report says why patients did not turn up, not only how many did not. A visit closed without a reason
// is counted as Unspecified so the buckets still add up to the no-show total.
public class NoShowReasonReportTests(PostgresFixture db) : Phase2TestBase(db)
{
    // The range is taken from the visits' own clinic days rather than from "today", so a run near midnight does not
    // fall off the end of the report.
    private static string RangeOf(params Slot[] slots)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
        var days = slots
            .Select(s => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(s.StartsAt, zone)))
            .OrderBy(d => d)
            .ToList();
        return $"from={days[0]:yyyy-MM-dd}&to={days[^1]:yyyy-MM-dd}";
    }

    [Fact]
    public async Task The_report_groups_no_shows_by_the_desks_reason()
    {
        Enable(FeatureKeys.Reports);
        var slotA = await SlotAsync(TimeSpan.FromHours(2));
        var slotB = await SlotAsync(TimeSpan.FromHours(3));
        var slotC = await SlotAsync(TimeSpan.FromHours(4));
        var withReason = await World.BookAsync(await World.NewPatientAsync(), slotA);
        var withoutReason = await World.BookAsync(await World.NewPatientAsync(), slotB);
        var completed = await World.BookAsync(await World.NewPatientAsync(), slotC);
        Factory.Clock.Advance(TimeSpan.FromHours(5));

        Assert.Equal(200, (await Staff.PostAsync($"{Dash(withReason)}/no-show", new { reason = "Transport" })).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(withoutReason)}/no-show")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(completed)}/complete")).StatusCode);

        var report = await Staff.GetAsync($"/api/v1/dashboard/reports/bookings?{RangeOf(slotA, slotB, slotC)}");

        Assert.Equal(200, report.StatusCode);
        Assert.Equal(2, report["totals"].GetProperty("noShow").GetInt32());
        var reasons = report["noShowByReason"].EnumerateArray()
            .ToDictionary(r => r.GetProperty("reason").GetString()!, r => r.GetProperty("count").GetInt32());
        Assert.Equal(1, reasons["Transport"]);
        Assert.Equal(1, reasons[ReportService.UnspecifiedReason]);
        Assert.Equal(2, reasons.Values.Sum());
    }

    [Fact]
    public async Task The_export_carries_the_reasons_under_the_bookings_table()
    {
        Enable(FeatureKeys.Reports);
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var visit = await World.BookAsync(await World.NewPatientAsync(), slot);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(visit)}/no-show", new { reason = "Forgot", note = "خبطت ميعاد" })).StatusCode);

        var csv = await Staff.Client.GetAsync($"/api/v1/dashboard/reports/bookings?{RangeOf(slot)}&format=csv");
        var text = System.Text.Encoding.UTF8.GetString((await csv.Content.ReadAsByteArrayAsync())[3..]);

        Assert.Equal(System.Net.HttpStatusCode.OK, csv.StatusCode);
        Assert.StartsWith("period,booked,completed,cancelled,noShow", text);
        Assert.Contains("reason,noShow", text);
        Assert.Contains("Forgot,1", text);
        // The desk's own words stay out of the export: the report groups by the picklist answer.
        Assert.DoesNotContain("خبطت ميعاد", text);
    }
}
