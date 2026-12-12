using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The split Ahmed confirmed on Dec 12, 2026 from the QA report's open question (section 6): reception runs the
// clinic's day and reads the bookings report, and the money stays with the clinic admin. Pinned in one place so a
// later change to either half shows up as a decision instead of a side effect.
public class ReceptionPermissionSplitTests(PostgresFixture db) : Phase2TestBase(db)
{
    // Every screen that is money: what the clinic spent, the payroll, what was handed out before it was earned, and
    // the staff records those hang off.
    private static readonly string[] MoneyRoutes =
    [
        "/api/v1/dashboard/expenses",
        "/api/v1/dashboard/payslips",
        "/api/v1/dashboard/advances",
        "/api/v1/dashboard/staff",
    ];

    [Fact]
    public async Task Reception_reads_the_bookings_report_and_is_refused_the_money()
    {
        Enable(FeatureKeys.Reports, FeatureKeys.ClinicFinance, FeatureKeys.TeamManagement);
        var today = ClinicTime.LocalDate(Now, Cairo);

        var bookings = await Staff.GetAsync($"/api/v1/dashboard/reports/bookings?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, bookings.StatusCode);
        Assert.True(bookings.Body.TryGetProperty("totals", out _), "the report itself, not an empty body");

        foreach (var route in MoneyRoutes)
        {
            var refused = await Staff.GetAsync(route);
            Assert.Equal(403, refused.StatusCode);
            Assert.Equal(ErrorCodes.Forbidden, refused.Code);
        }
    }

    [Fact]
    public async Task The_clinic_admin_reads_the_money()
    {
        Enable(FeatureKeys.ClinicFinance, FeatureKeys.TeamManagement);

        foreach (var route in MoneyRoutes)
        {
            Assert.Equal(200, (await ClinicAdmin.GetAsync(route)).StatusCode);
        }
    }
}
