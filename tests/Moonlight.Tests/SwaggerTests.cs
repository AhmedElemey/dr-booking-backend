using Microsoft.Extensions.DependencyInjection;

using Swashbuckle.AspNetCore.Swagger;

namespace Moonlight.Tests;

public class SwaggerTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    // Every endpoint of spec section 4.
    public static readonly string[] SpecEndpoints =
    [
        "POST /api/v1/auth/otp/request",
        "POST /api/v1/auth/otp/verify",
        "POST /api/v1/auth/refresh",
        "POST /api/v1/auth/logout",
        "POST /api/v1/auth/clinic",
        "GET /api/v1/me",
        "PUT /api/v1/me",
        "DELETE /api/v1/me",
        "PUT /api/v1/me/device-tokens",
        "DELETE /api/v1/me/device-tokens/{id}",
        "GET /api/v1/specialties",
        "GET /api/v1/places",
        "GET /api/v1/cities",
        "GET /api/v1/doctors",
        "GET /api/v1/doctors/{idOrSlug}",
        "GET /api/v1/doctors/{idOrSlug}/slots",
        "POST /api/v1/appointments",
        "GET /api/v1/appointments",
        "GET /api/v1/appointments/{id}",
        "POST /api/v1/appointments/{id}/cancel",
        "POST /api/v1/appointments/{id}/reschedule",
        "GET /api/v1/dashboard/appointments",
        "GET /api/v1/dashboard/appointments/deletion-notices",
        "GET /api/v1/dashboard/visits/open",
        "GET /api/v1/dashboard/visits/due-back",
        "GET /api/v1/dashboard/appointments/{id}",
        "POST /api/v1/dashboard/appointments",
        "POST /api/v1/dashboard/appointments/{id}/reschedule",
        "POST /api/v1/dashboard/appointments/{id}/cancel",
        "POST /api/v1/dashboard/appointments/{id}/approve",
        "POST /api/v1/dashboard/appointments/{id}/reject",
        "POST /api/v1/dashboard/appointments/{id}/complete",
        "POST /api/v1/dashboard/appointments/{id}/no-show",
        "POST /api/v1/dashboard/appointments/{id}/correct-status",
        "GET /api/v1/dashboard/doctors",
        "GET /api/v1/dashboard/doctors/{id}",
        "PUT /api/v1/dashboard/doctors/{id}",
        "PUT /api/v1/dashboard/doctors/{id}/photo",
        "DELETE /api/v1/dashboard/doctors/{id}/photo",
        "GET /api/v1/dashboard/doctors/{id}/verification",
        "PUT /api/v1/dashboard/doctors/{id}/verification",
        "GET /api/v1/dashboard/doctors/{id}/verification/card",
        "GET /api/v1/dashboard/doctors/{id}/services",
        "POST /api/v1/dashboard/doctors/{id}/services",
        "PUT /api/v1/dashboard/doctors/{id}/services/{serviceId}",
        "DELETE /api/v1/dashboard/doctors/{id}/services/{serviceId}",
        "GET /api/v1/dashboard/doctors/{id}/slots",
        "POST /api/v1/dashboard/doctors/{id}/slots",
        "POST /api/v1/dashboard/doctors/{id}/slots/bulk",
        "POST /api/v1/dashboard/doctors/{id}/slots/{slotId}/block",
        "POST /api/v1/dashboard/doctors/{id}/slots/{slotId}/unblock",
        "DELETE /api/v1/dashboard/doctors/{id}/slots/{slotId}",
        "DELETE /api/v1/dashboard/doctors/{id}/slots",
        "GET /api/v1/dashboard/clinic",
        "PUT /api/v1/dashboard/clinic",
        "GET /api/v1/admin/clinics",
        "POST /api/v1/admin/clinics",
        "PATCH /api/v1/admin/clinics/{id}/active",
        "POST /api/v1/admin/clinics/{id}/users",
        "GET /api/v1/admin/clinics/{id}/users",
        "GET /api/v1/admin/clinics/{id}/features",
        "PUT /api/v1/admin/clinics/{id}/features",
        "PATCH /api/v1/admin/users/{id}/active",
        "PATCH /api/v1/admin/users/{id}/admin",
        "DELETE /api/v1/admin/users/{id}/clinics/{clinicId}",
        "GET /health",
        "GET /health/details",
        "GET /api/v1/features",
        "GET /api/v1/branding",
        "GET /api/v1/branding/logo",
    ];

    // Every endpoint of docs/FEATURES-PHASE2.md.
    public static readonly string[] Phase2Endpoints =
    [
        "GET /api/v1/clinics/{clinicId}/holidays",
        "GET /api/v1/dashboard/treatment-plans/{id}/installments",
        "POST /api/v1/dashboard/treatment-plans/{id}/installments",
        "POST /api/v1/dashboard/treatment-plans/{id}/installments/split",
        "PUT /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}",
        "DELETE /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}",
        "POST /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}/payments",
        "POST /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}/payments/{paymentId}/cancel",
        "GET /api/v1/dashboard/patients/{userId}/plan-balance",
        // The clinic's no-show rule (Ahmed, Dec 21, 2026): the rule as the clinic admin reads and saves it.
        "GET /api/v1/dashboard/settings/no-show",
        "PUT /api/v1/dashboard/settings/no-show",
        "GET /api/v1/dashboard/settings/plan-discount",
        "PUT /api/v1/dashboard/settings/plan-discount",
        "POST /api/v1/dashboard/treatment-plans/{id}/discount",
        "DELETE /api/v1/dashboard/treatment-plans/{id}/discount",
        // The clinic's own patient list (F6.1, issue #290): the admin takes a person off it.
        "DELETE /api/v1/dashboard/patients/roster/{rosterId}",
        "POST /api/v1/dashboard/patients/import/preview",
        "POST /api/v1/dashboard/patients/import",
        // Partial refund (Ahmed, Dec 21, 2026): part of a desk payment given back, the payment itself left in place.
        "POST /api/v1/dashboard/payments/{id}/partial-refund",
        // Payment receipt (F5, Dec 22, 2026): what the printed receipt carries, for a desk payment or a plan payment.
        "GET /api/v1/dashboard/payments/{id}/receipt",
        // Patient blocking (Ahmed, Dec 21, 2026): the clinic's own list, one patient's state, and the three writes.
        "GET /api/v1/dashboard/patient-blocks",
        "GET /api/v1/dashboard/patient-blocks/{patientUserId}",
        "POST /api/v1/dashboard/patient-blocks/{patientUserId}",
        "POST /api/v1/dashboard/patient-blocks/{patientUserId}/unblock",
        "POST /api/v1/dashboard/patient-blocks/{patientUserId}/cancel-upcoming",
        // A patient's favourite doctors (F9): the list, the save and the removal, all of the caller's own.
        "GET /api/v1/me/favorites",
        "POST /api/v1/me/favorites/{doctorId}",
        "DELETE /api/v1/me/favorites/{doctorId}",
        // Patient reports about a clinic (Ahmed, Dec 21, 2026): the patient's one write, and nothing for the dashboard.
        "POST /api/v1/clinics/{idOrSlug}/reports",
        // Doctor leave: one doctor's leaves, the clinic-wide list, the cancel, and the bookings a leave runs into.
        "GET /api/v1/dashboard/doctors/{doctorId}/leaves",
        "POST /api/v1/dashboard/doctors/{doctorId}/leaves",
        "POST /api/v1/dashboard/doctors/{doctorId}/leaves/{leaveId}/cancel",
        "GET /api/v1/dashboard/doctors/{doctorId}/leaves/{leaveId}/conflicts",
        "GET /api/v1/dashboard/doctor-leaves",

        // The doctor's own Google Calendar: connect, come back, read the state, give it up.
        "GET /api/v1/dashboard/calendar",
        "POST /api/v1/dashboard/calendar/connect",
        "DELETE /api/v1/dashboard/calendar",
        "GET /api/v1/dashboard/calendar/callback",
        "GET /api/v1/dashboard/patients/{userId}/treatment-plans",
        "POST /api/v1/dashboard/patients/{userId}/treatment-plans",
        "GET /api/v1/dashboard/treatment-plans/{id}",
        "PUT /api/v1/dashboard/treatment-plans/{id}",
        "DELETE /api/v1/dashboard/treatment-plans/{id}",
        "POST /api/v1/dashboard/treatment-plans/{id}/stages",
        "PUT /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}",
        "DELETE /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}",
        "POST /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}/items",
        "PUT /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}/items/{itemId}",
        "DELETE /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}/items/{itemId}",
        "GET /api/v1/dashboard/holidays",
        "POST /api/v1/dashboard/holidays",
        "DELETE /api/v1/dashboard/holidays/{id}",
        "POST /api/v1/dashboard/holidays/import-egypt",
        "GET /api/v1/dashboard/holidays/{id}/conflicts",
        "GET /api/v1/dashboard/working-hours-templates",
        "POST /api/v1/dashboard/working-hours-templates",
        "PUT /api/v1/dashboard/working-hours-templates/{id}",
        "DELETE /api/v1/dashboard/working-hours-templates/{id}",
        "GET /api/v1/dashboard/finance/cash-close",
        "POST /api/v1/dashboard/finance/cash-close",
        "GET /api/v1/dashboard/finance/cash-close/history",
        "POST /api/v1/dashboard/finance/cash-close/{id}/reopen",
        "GET /api/v1/dashboard/prescription-templates",
        "POST /api/v1/dashboard/prescription-templates",
        "PUT /api/v1/dashboard/prescription-templates/{id}",
        "DELETE /api/v1/dashboard/prescription-templates/{id}",
        "POST /api/v1/dashboard/doctors/{id}/slots/apply-template",
        "POST /api/v1/dashboard/doctors",
        "POST /api/v1/waiting-list",
        "GET /api/v1/waiting-list",
        "DELETE /api/v1/waiting-list/{id}",
        "GET /api/v1/dashboard/waiting-list",
        "POST /api/v1/dashboard/waiting-list/{id}/notify",
        "GET /api/v1/me/family",
        "POST /api/v1/me/family",
        "PUT /api/v1/me/family/{id}",
        "DELETE /api/v1/me/family/{id}",
        "GET /api/v1/dashboard/messages",
        "POST /api/v1/appointments/{id}/pay",
        "GET /api/v1/payments/{id}",
        "POST /api/v1/payments/webhook/{provider}",
        "GET /api/v1/payments/return",
        "GET /api/v1/payments/mock-checkout/{paymentId}",
        "GET /api/v1/dashboard/payments",
        "GET /api/v1/dashboard/payments/plan",
        "POST /api/v1/dashboard/payments/{id}/method",
        "GET /api/v1/dashboard/procedures",
        "POST /api/v1/dashboard/procedures",
        "PUT /api/v1/dashboard/procedures/{id}",
        "POST /api/v1/dashboard/appointments/{id}/mark-paid",
        "POST /api/v1/dashboard/payments/{id}/refund",
        "GET /api/v1/insurance-providers",
        "GET /api/v1/dashboard/insurance-providers",
        "POST /api/v1/dashboard/insurance-providers",
        "PUT /api/v1/dashboard/insurance-providers/{id}",
        "DELETE /api/v1/dashboard/insurance-providers/{id}",
        "PUT /api/v1/dashboard/doctors/{id}/insurance-providers",
        "POST /api/v1/dashboard/appointments/{id}/insurance",
        "GET /api/v1/dashboard/clinic/features",
        "GET /api/v1/dashboard/clinic/link",
        "GET /api/v1/dashboard/clinic/link/qr.png",
        "GET /api/v1/dashboard/clinic/link/qr.svg",
        "PUT /api/v1/dashboard/clinic/features",
        "GET /api/v1/dashboard/lab-orders",
        "POST /api/v1/dashboard/lab-orders",
        "PUT /api/v1/dashboard/lab-orders/{id}",
        "POST /api/v1/dashboard/lab-orders/{id}/status",
        "POST /api/v1/dashboard/lab-orders/{id}/expense",

        "GET /api/v1/dashboard/inventory/items",
        "POST /api/v1/dashboard/inventory/items",
        "PUT /api/v1/dashboard/inventory/items/{id}",
        "POST /api/v1/dashboard/inventory/items/{id}/movements",
        "GET /api/v1/dashboard/inventory/items/{id}/movements",
        "POST /api/v1/dashboard/inventory/items/{id}/purchase",
        "GET /api/v1/dashboard/patients",
        "GET /api/v1/dashboard/patients/balances",
        "POST /api/v1/dashboard/patients/{userId}/payments",
        "GET /api/v1/dashboard/patients/{userId}",
        "PUT /api/v1/dashboard/patients/{userId}/medical-info",
        "POST /api/v1/dashboard/patients/{userId}/records",
        "PUT /api/v1/dashboard/records/{id}",
        "DELETE /api/v1/dashboard/records/{id}",
        "PUT /api/v1/dashboard/records/{id}/attachment",
        "GET /api/v1/dashboard/patients/{userId}/chart",
        "POST /api/v1/dashboard/patients/{userId}/chart",
        "PUT /api/v1/dashboard/chart/{id}",
        "DELETE /api/v1/dashboard/chart/{id}",
        "GET /api/v1/dashboard/records/{id}/attachment",
        "GET /api/v1/me/records/{id}/attachment",
        "GET /api/v1/me/records",
        "POST /api/v1/appointments/{id}/review",
        "GET /api/v1/doctors/{idOrSlug}/reviews",
        "GET /api/v1/dashboard/reviews",
        "POST /api/v1/dashboard/reviews/{id}/hide",
        "POST /api/v1/dashboard/reviews/{id}/publish",
        "PUT /api/v1/dashboard/reviews/{id}/reply",
        "GET /api/v1/promotions",
        "GET /api/v1/promotions/home",
        "POST /api/v1/coupons/validate",
        "GET /api/v1/dashboard/coupons",
        "POST /api/v1/dashboard/coupons",
        "GET /api/v1/dashboard/coupons/{id}",
        "PUT /api/v1/dashboard/coupons/{id}",
        "DELETE /api/v1/dashboard/coupons/{id}",
        "GET /api/v1/dashboard/coupons/{id}/redemptions",
        "GET /api/v1/dashboard/offers",
        "POST /api/v1/dashboard/offers/{couponId}/request-home",
        "GET /api/v1/dashboard/recall-campaigns",
        "POST /api/v1/dashboard/recall-campaigns",
        "GET /api/v1/dashboard/recall-campaigns/{id}",
        "PUT /api/v1/dashboard/recall-campaigns/{id}",
        "DELETE /api/v1/dashboard/recall-campaigns/{id}",
        "POST /api/v1/dashboard/recall-campaigns/{id}/preview",
        "POST /api/v1/dashboard/recall-campaigns/{id}/send-now",
        "GET /api/v1/dashboard/recall-campaigns/{id}/sends",
        "GET /api/v1/dashboard/reports/bookings",
        "GET /api/v1/dashboard/reports/revenue",
        "GET /api/v1/appointments/{id}/video",
        "GET /api/v1/dashboard/appointments/{id}/video",
        "GET /api/v1/dashboard/appointments/queue",
        "POST /api/v1/dashboard/appointments/{id}/check-in",
        "POST /api/v1/dashboard/appointments/{id}/start",
            "GET /api/v1/dashboard/patients/{userId}/access-log",
        "GET /api/v1/regions",
        "GET /api/v1/clinics/{slug}",
        "GET /c/{slug}",
        "GET /d/{slug}",
        "PUT /api/v1/dashboard/clinic/logo",
        "DELETE /api/v1/dashboard/clinic/logo",
        "PUT /api/v1/dashboard/clinic/cover",
        "DELETE /api/v1/dashboard/clinic/cover",
];

    // Every endpoint of docs/TEAM.md (clinic team management).
    public static readonly string[] ClinicSignupEndpoints =
    [
        "POST /api/v1/clinic-signups",
    ];

    public static readonly string[] TeamEndpoints =
    [
        "GET /api/v1/dashboard/permissions",
        "GET /api/v1/dashboard/permissions/me",
        "PUT /api/v1/dashboard/permissions/roles/{role}",
        "PUT /api/v1/dashboard/permissions/members/{userId}",
        "GET /api/v1/dashboard/staff",
        "POST /api/v1/dashboard/staff",
        "GET /api/v1/dashboard/staff/{id}",
        "PUT /api/v1/dashboard/staff/{id}",
        "POST /api/v1/dashboard/staff/{id}/end",
        "POST /api/v1/dashboard/staff/{id}/reactivate",
        "PUT /api/v1/dashboard/staff/{id}/link",
        "DELETE /api/v1/dashboard/staff/{id}/link",
        "DELETE /api/v1/dashboard/staff/{id}/membership",
        "DELETE /api/v1/dashboard/team/{userId}",
        "GET /api/v1/dashboard/staff/linkable",
        "GET /api/v1/dashboard/staff/{id}/salary-history",
        "GET /api/v1/dashboard/staff/{id}/audit",
        "GET /api/v1/dashboard/attendance",
        "POST /api/v1/dashboard/attendance/check-in",
        "POST /api/v1/dashboard/attendance/check-out",
        "GET /api/v1/dashboard/attendance/schedule/{staffMemberId}",
        "PUT /api/v1/dashboard/attendance/schedule/{staffMemberId}",
        "GET /api/v1/dashboard/advances",
        "POST /api/v1/dashboard/advances",
        "GET /api/v1/dashboard/advances/balances",
        "GET /api/v1/dashboard/advances/{id}",
        "POST /api/v1/dashboard/advances/{id}/cancel",
        "GET /api/v1/dashboard/payslips",
        "POST /api/v1/dashboard/payslips",
        "GET /api/v1/dashboard/payslips/suggestion",
        "GET /api/v1/dashboard/payslips/{id}",
        "PUT /api/v1/dashboard/payslips/{id}",
        "POST /api/v1/dashboard/payslips/{id}/lines",
        "POST /api/v1/dashboard/payslips/{id}/lines/{lineId}/cancel",
        "POST /api/v1/dashboard/payslips/{id}/finalize",
        "POST /api/v1/dashboard/payslips/{id}/mark-paid",
        "POST /api/v1/dashboard/payslips/{id}/reopen",
        "GET /api/v1/dashboard/payslips/{id}/print",
        "GET /api/v1/dashboard/expenses",
        "POST /api/v1/dashboard/expenses",
        "GET /api/v1/dashboard/expenses/{id}",
        "POST /api/v1/dashboard/expenses/{id}/void",
        "PUT /api/v1/dashboard/expenses/{id}/receipt",
        "GET /api/v1/dashboard/expenses/{id}/receipt",
        "GET /api/v1/dashboard/expenses/categories",
        "POST /api/v1/dashboard/expenses/categories",
        "GET /api/v1/dashboard/expenses/money-out",
        "GET /api/v1/me/attendance",
        "POST /api/v1/me/attendance/check-in",
        "POST /api/v1/me/attendance/check-out",
    ];

    // The console sign-in is anonymous by design: the phone code opens only a challenge, and the session needs the
    // authenticator code as well.
    public static readonly string[] ConsoleEndpoints =
    [
        "POST /api/v1/console/session",
        "POST /api/v1/console/session/totp/enrol",
        "POST /api/v1/console/session/totp",
        "POST /api/v1/console/session/password",
    ];

    private static readonly string[] Anonymous =
    [
        "GET /api/v1/clinics/{clinicId}/holidays",
        "GET /api/v1/insurance-providers",
        "GET /api/v1/promotions",
        "GET /api/v1/promotions/home",
        "GET /api/v1/doctors/{idOrSlug}/reviews",
        "POST /api/v1/payments/webhook/{provider}",
        "GET /api/v1/payments/return",
        "GET /api/v1/payments/mock-checkout/{paymentId}",
        "POST /api/v1/auth/otp/request",
        "POST /api/v1/auth/otp/verify",
        "POST /api/v1/auth/refresh",
        "GET /api/v1/specialties",
        "GET /api/v1/places",
        "GET /api/v1/cities",
        "GET /api/v1/regions",
        "GET /api/v1/clinics/{slug}",
        "GET /c/{slug}",
        "GET /d/{slug}",
        "GET /api/v1/doctors",
        "GET /api/v1/doctors/{idOrSlug}",
        "GET /api/v1/doctors/{idOrSlug}/slots",
        "GET /api/v1/features",
        "POST /api/v1/clinic-signups",
        "GET /api/v1/branding",
        "GET /api/v1/branding/logo",
        "POST /api/v1/console/session",
        "POST /api/v1/console/session/totp/enrol",
        "POST /api/v1/console/session/totp",
        "GET /api/v1/dashboard/calendar/callback",
        "GET /health",
        "GET /health/details",
    ];

    [Fact]
    public async Task Every_endpoint_of_the_spec_is_documented_with_a_summary_and_responses()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var document = factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");

        var documented = document.Paths
            .SelectMany(p => p.Value.Operations.Select(o => (Key: $"{o.Key.ToString().ToUpperInvariant()} {p.Key}", Operation: o.Value)))
            .ToDictionary(x => x.Key, x => x.Operation);

        var expected = SpecEndpoints.Concat(Phase2Endpoints).Concat(ClinicSignupEndpoints).Concat(TeamEndpoints).Concat(ConsoleEndpoints).ToArray();
        Assert.Empty(expected.Except(documented.Keys));
        Assert.Empty(documented.Keys.Except(expected));
        foreach (var (key, operation) in documented)
        {
            Assert.False(string.IsNullOrWhiteSpace(operation.Summary), $"{key} has no summary");
            Assert.NotEmpty(operation.Responses);
            var requiresAuth = !Anonymous.Contains(key);
            Assert.Equal(requiresAuth, operation.Security.Count > 0);
            if (requiresAuth)
            {
                Assert.Contains("401", operation.Responses.Keys);
            }
        }
    }

    [Fact]
    public async Task The_document_declares_the_bearer_scheme_and_the_problem_shape()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var document = factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");

        Assert.Contains("Bearer", document.Components.SecuritySchemes.Keys);
        Assert.Contains("ApiProblem", document.Components.Schemas.Keys);
        Assert.Contains(document.Components.Schemas["ApiProblem"].Properties.Keys, k => k == "code");
    }

    [Fact]
    public async Task Swagger_ui_is_not_exposed_outside_development()
    {
        await using var testing = new MoonlightApiFactory(db.ConnectionString);
        Assert.Equal(404, (int)(await testing.CreateClient().GetAsync("/swagger/v1/swagger.json")).StatusCode);
    }
}
