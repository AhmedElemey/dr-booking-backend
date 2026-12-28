using Moonlight.Api.Console.Features.Admins;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Console.Features.Catalog;
using Moonlight.Api.Console.Features.Clinics;
using Moonlight.Api.Console.Features.Offers;
using Moonlight.Api.Console.Features.Places;
using Moonlight.Api.Console.Features.Platform;
using Moonlight.Api.Console.Features.Promotions;
using Moonlight.Api.Console.Features.Reports;
using Moonlight.Api.Console.Features.Signups;
using Moonlight.Api.Console.Features.Stats;
using Moonlight.Api.Console.Features.Subscriptions;
using Moonlight.Api.Console.Features.Verifications;

namespace Moonlight.Api.Console;

/// <summary>
/// The console's own routes, served by this API on the clinic's real tables. Nothing here provisions anything: a clinic
/// is a row, and its switches are rows next to it.
/// </summary>
public static class ConsoleRegistration
{
    public const string RoutePrefix = "/api/v1/console";

    public const string AdminPolicy = "ConsoleAdmin";

    // The clinic API's own bearer scheme plus the console's, for the few clinic routes a console session may also open.
    // "Bearer" is the clinic scheme's name; the console's is ConsoleOptions.Scheme.
    public const string ClinicOrConsole = "Bearer,Console";

    public static void MapConsoleApi(this WebApplication app)
    {
        // Internal surface: kept out of the clinic API's OpenAPI document, which keeps its documented contract.
        var api = app.MapGroup(RoutePrefix)
            .RequireAuthorization(AdminPolicy)
            .ExcludeFromDescription();
        api.MapPlatform();
        api.MapPlatformAdmins();
        api.MapConsoleSecurity();
        api.MapCatalog();
        api.MapClinics();
        api.MapClinicRequests();
        api.MapPlaces();
        api.MapOffers();
        api.MapOfferBanners();
        api.MapPlatformCoupons();
        api.MapAudit();
        api.MapClinicReports();
        api.MapDoctorVerifications();
        api.MapClinicSubscriptions();
        api.MapPlatformStats();
    }
}
