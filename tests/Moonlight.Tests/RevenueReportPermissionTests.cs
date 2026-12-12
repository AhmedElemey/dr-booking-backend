using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The clinic's revenue is money, and money stays with the clinic admin - the same rule the finance screens follow.
// Ahmed, Dec 12, 2026: the admin is the doctor who owns the clinic; a regular doctor and reception are refused.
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

    // The doctor who owns the clinic: a doctor account whose membership on the clinic is an admin one.
    private async Task<Session> OwnerAsync()
    {
        var doctor = await World.NewDoctorAsync(Clinic, "Dr Owner");
        await World.WithDbAsync(async d =>
        {
            var membership = await d.Memberships.FirstAsync(m => m.UserId == doctor.UserId);
            membership.IsClinicAdmin = true;
            await d.SaveChangesAsync();
            return 0;
        });
        var user = await World.WithDbAsync(d => d.Users.FindAsync(doctor.UserId).AsTask());
        return await World.LoginAsync(user!);
    }

    [Fact]
    public async Task The_clinic_admin_doctor_reads_the_revenue_report()
    {
        Enable(FeatureKeys.Reports);
        var owner = await OwnerAsync();

        var report = await owner.GetAsync(Route);
        Assert.Equal(200, report.StatusCode);
        Assert.True(report.Body.TryGetProperty("totals", out _), "the report itself, not an empty body");

        // The CSV download is the same report: read raw, it is not JSON.
        var csv = await owner.Client.GetAsync(Route + "&format=csv");
        Assert.Equal(System.Net.HttpStatusCode.OK, csv.StatusCode);
    }

    [Fact]
    public async Task A_regular_doctor_and_reception_are_refused_the_revenue_report()
    {
        Enable(FeatureKeys.Reports);

        foreach (var session in new[] { DoctorSession, Staff })
        {
            var refused = await session.GetAsync(Route);
            Assert.Equal(403, refused.StatusCode);
            Assert.Equal(ErrorCodes.Forbidden, refused.Code);

            // The CSV download is the same report, so it is behind the same gate.
            var csv = await session.GetAsync(Route + "&format=csv");
            Assert.Equal(403, csv.StatusCode);
        }
    }

    [Fact]
    public async Task The_clinic_admin_staff_account_reads_the_revenue_report()
    {
        Enable(FeatureKeys.Reports);

        var report = await ClinicAdmin.GetAsync(Route);
        Assert.Equal(200, report.StatusCode);
    }
}
