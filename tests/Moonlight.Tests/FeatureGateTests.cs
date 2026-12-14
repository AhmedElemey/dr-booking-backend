using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// D-11: a feature switch closes its dashboard routes at the API, not only on the screens. One case per gated feature:
// 403 FEATURE_DISABLED while the switch is off, and the route answers normally once the clinic has it on.
public class FeatureGateTests(PostgresFixture db) : Phase2TestBase(db)
{
    public static IEnumerable<object[]> GatedRoutes()
    {
        static object[] Gate(string feature, string url) => [feature, url];

        yield return Gate(FeatureKeys.HolidayCalendar, "/api/v1/dashboard/holidays");
        yield return Gate(FeatureKeys.WorkingHoursTemplates, "/api/v1/dashboard/working-hours-templates");
        yield return Gate(FeatureKeys.WaitingList, "/api/v1/dashboard/waiting-list");
        yield return Gate(FeatureKeys.LiveQueue, "/api/v1/dashboard/appointments/queue");
        yield return Gate(FeatureKeys.WhatsappReminders, "/api/v1/dashboard/messages");
        yield return Gate(FeatureKeys.Insurance, "/api/v1/dashboard/insurance-providers");
        yield return Gate(FeatureKeys.PatientRecords, "/api/v1/dashboard/patients");
        yield return Gate(FeatureKeys.Reviews, "/api/v1/dashboard/reviews");
        yield return Gate(FeatureKeys.Promotions, "/api/v1/dashboard/coupons");
        yield return Gate(FeatureKeys.RecallCampaigns, "/api/v1/dashboard/recall-campaigns");
        yield return Gate(FeatureKeys.Reports, "/api/v1/dashboard/reports/bookings");
        yield return Gate(FeatureKeys.TeamManagement, "/api/v1/dashboard/staff");
        yield return Gate(FeatureKeys.ClinicFinance, "/api/v1/dashboard/expenses");
    }

    [Theory]
    [MemberData(nameof(GatedRoutes))]
    public async Task A_gated_route_answers_403_FEATURE_DISABLED_while_off_and_normally_when_on(string feature, string url)
    {
        var off = await ClinicAdmin.GetAsync(url);

        Assert.Equal(403, off.StatusCode);
        Assert.Equal("FEATURE_DISABLED", off.Code);
        Assert.Equal(feature, off["feature"].GetString());

        Enable(feature);
        var on = await ClinicAdmin.GetAsync(url);

        Assert.Equal(200, on.StatusCode);
    }
}
