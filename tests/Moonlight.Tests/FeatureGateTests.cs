using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// D-11: a feature switch closes its routes at the API, not only on the screens. One case per gated feature: 403
// FEATURE_DISABLED while the switch is off, and the route answers normally once the clinic has it on.
public class FeatureGateTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static readonly Guid Id = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public enum Who { Anonymous, Patient }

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

    // The online-only payment routes, which are the ones that move money over the internet. onlinePayments is off for
    // the whole platform (FeatureKeys.ForcedOff) until each clinic has its own Paymob account, so these answer 403 and
    // there is no "on" side to test. Cash is the other half of the rule and stays open: the payments list, recording a
    // cash payment and a cash refund are reception work, held by PaymentTests.
    public static IEnumerable<object[]> OnlineOnlyRoutes()
    {
        static object[] Route(string method, string url, Who who) => [method, url, who];

        yield return Route("POST", $"/api/v1/appointments/{Id}/pay", Who.Patient);
        yield return Route("GET", $"/api/v1/payments/{Id}", Who.Patient);
        yield return Route("POST", "/api/v1/payments/webhook/mock", Who.Anonymous);
        yield return Route("GET", "/api/v1/payments/return", Who.Anonymous);
        yield return Route("GET", $"/api/v1/payments/mock-checkout/{Id}", Who.Anonymous);
    }

    [Theory]
    [MemberData(nameof(OnlineOnlyRoutes))]
    public async Task An_online_only_payment_route_answers_403_FEATURE_DISABLED_while_online_payments_are_off(string method, string url, Who who)
    {
        var session = who == Who.Patient ? await World.NewPatientAsync() : World.Anonymous();

        var response = await session.SendAsync(new HttpMethod(method), url, method == "POST" ? new { } : null);

        Assert.Equal(403, response.StatusCode);
        Assert.Equal("FEATURE_DISABLED", response.Code);
        Assert.Equal(FeatureKeys.OnlinePayments, response["feature"].GetString());
    }
}
