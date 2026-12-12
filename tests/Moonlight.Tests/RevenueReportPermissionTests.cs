using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The clinic's revenue is money, and money stays with the clinic admin - the same rule the finance screens follow.
// Reception reads the bookings report (ReceptionPermissionSplitTests) and not this; a doctor does not read it either.
public class RevenueReportPermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private string Route
    {
        get
        {
            var today = ClinicTime.LocalDate(Now, Cairo);
            return $"/api/v1/dashboard/reports/revenue?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}";
        }
    }

    [Fact]
    public async Task Reception_and_a_doctor_are_refused_the_revenue_report()
    {
        Enable(FeatureKeys.Reports);

        foreach (var session in new[] { Staff, DoctorSession })
        {
            var refused = await session.GetAsync(Route);
            Assert.Equal(403, refused.StatusCode);
            Assert.Equal(ErrorCodes.Forbidden, refused.Code);
        }

        // The CSV download is the same report, so it is behind the same gate.
        var csv = await Staff.GetAsync(Route + "&format=csv");
        Assert.Equal(403, csv.StatusCode);
    }

    [Fact]
    public async Task The_clinic_admin_reads_the_revenue_report()
    {
        Enable(FeatureKeys.Reports);

        var report = await ClinicAdmin.GetAsync(Route);
        Assert.Equal(200, report.StatusCode);
        Assert.True(report.Body.TryGetProperty("totals", out _), "the report itself, not an empty body");
    }
}
