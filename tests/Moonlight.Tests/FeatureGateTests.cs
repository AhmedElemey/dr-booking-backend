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

    // Coupons and recall campaigns: a read is gated exactly like a write, one case per endpoint of each controller.
    public static IEnumerable<object[]> CouponRoutes()
    {
        static object[] Route(string method, string url) => [method, url];

        yield return Route("GET", "/api/v1/dashboard/coupons");
        yield return Route("GET", $"/api/v1/dashboard/coupons/{Id}");
        yield return Route("POST", "/api/v1/dashboard/coupons");
        yield return Route("PUT", $"/api/v1/dashboard/coupons/{Id}");
        yield return Route("DELETE", $"/api/v1/dashboard/coupons/{Id}");
        yield return Route("GET", $"/api/v1/dashboard/coupons/{Id}/redemptions");
    }

    public static IEnumerable<object[]> RecallCampaignRoutes()
    {
        static object[] Route(string method, string url) => [method, url];

        yield return Route("GET", "/api/v1/dashboard/recall-campaigns");
        yield return Route("GET", $"/api/v1/dashboard/recall-campaigns/{Id}");
        yield return Route("POST", "/api/v1/dashboard/recall-campaigns");
        yield return Route("PUT", $"/api/v1/dashboard/recall-campaigns/{Id}");
        yield return Route("DELETE", $"/api/v1/dashboard/recall-campaigns/{Id}");
        yield return Route("POST", $"/api/v1/dashboard/recall-campaigns/{Id}/preview");
        yield return Route("POST", $"/api/v1/dashboard/recall-campaigns/{Id}/send-now");
        yield return Route("GET", $"/api/v1/dashboard/recall-campaigns/{Id}/sends");
    }

    [Theory]
    [MemberData(nameof(CouponRoutes))]
    public async Task Every_coupon_endpoint_answers_403_while_promotions_is_off_and_gets_through_when_on(string method, string url) =>
        await AssertGateAsync(FeatureKeys.Promotions, method, url);

    [Theory]
    [MemberData(nameof(RecallCampaignRoutes))]
    public async Task Every_recall_campaign_endpoint_answers_403_while_its_feature_is_off_and_gets_through_when_on(string method, string url) =>
        await AssertGateAsync(FeatureKeys.RecallCampaigns, method, url);

    // Off: 403 FEATURE_DISABLED naming the feature, for a read and a write alike. On: the route gets past the gate and
    // answers for itself, which for an empty body or an id that does not exist is not 200, so the proof on that side is
    // that the gate no longer answers.
    private async Task AssertGateAsync(string feature, string method, string url)
    {
        object? body = method is "POST" or "PUT" ? new { } : null;

        var off = await ClinicAdmin.SendAsync(new HttpMethod(method), url, body);
        Assert.Equal(403, off.StatusCode);
        Assert.Equal("FEATURE_DISABLED", off.Code);
        Assert.Equal(feature, off["feature"].GetString());

        Enable(feature);
        var on = await ClinicAdmin.SendAsync(new HttpMethod(method), url, body);
        Assert.NotEqual(403, on.StatusCode);
        Assert.NotEqual("FEATURE_DISABLED", on.Code);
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
