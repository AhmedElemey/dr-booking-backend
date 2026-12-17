using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A platform coupon is the platform's own campaign: one code that works across clinics, the platform carries the discount,
// and its cap is one platform-wide cap. A clinic's own coupon still wins when the two share a code, because a booking never
// stacks two discounts.
public class PlatformCouponsTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private async Task<Session> ConsoleAsync() => await World.LoginAsync(await World.NewAdminAsync());

    private static Dictionary<string, object?> Body(string code, Action<Dictionary<string, object?>>? tweak = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["titleAr"] = "خصم المنصة",
            ["titleEn"] = "Platform offer",
            ["discountType"] = "Percent",
            ["value"] = 10,
            ["validFrom"] = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1).ToString("yyyy-MM-dd"),
            ["validTo"] = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30).ToString("yyyy-MM-dd"),
            ["perPatientLimit"] = 1,
            ["appliesToAllClinics"] = true,
            ["isActive"] = true,
        };
        tweak?.Invoke(body);
        return body;
    }

    private async Task<Session> NewPlatformCouponAsync(string code, Action<Dictionary<string, object?>>? tweak = null)
    {
        var console = await ConsoleAsync();
        var created = await console.PostAsync("/api/v1/console/platform-coupons", Body(code, tweak));
        // The body is in the message so a failure says which field the API refused.
        Assert.True(created.StatusCode == 200, $"POST platform-coupons answered {created.StatusCode}: {created.Body}");
        return console;
    }

    [Fact]
    public async Task A_platform_coupon_works_at_a_clinic_and_the_console_lists_it()
    {
        Enable(FeatureKeys.Promotions);
        var console = await NewPlatformCouponAsync("PLATFORM10");

        var list = await console.GetAsync("/api/v1/console/platform-coupons");
        var row = list.Body.GetProperty("items").EnumerateArray().Single(c => c.GetProperty("code").GetString() == "PLATFORM10");
        Assert.True(row.GetProperty("appliesToAllClinics").GetBoolean());

        var patient = await World.NewPatientAsync();
        var validate = await patient.PostAsync("/api/v1/coupons/validate", new { code = "PLATFORM10", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.Equal(200, validate.StatusCode);
        Assert.True(validate["valid"].GetBoolean());
        Assert.True(validate["discountEgp"].GetDecimal() > 0);
    }

    [Fact]
    public async Task A_platform_coupon_limited_to_other_clinics_is_refused_here()
    {
        Enable(FeatureKeys.Promotions);
        var other = await World.NewClinicAsync("Other Clinic");
        await NewPlatformCouponAsync("OTHERONLY", b =>
        {
            b["appliesToAllClinics"] = false;
            b["clinicIds"] = new[] { other.Id };
        });

        var patient = await World.NewPatientAsync();
        var validate = await patient.PostAsync("/api/v1/coupons/validate", new { code = "OTHERONLY", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.Equal(200, validate.StatusCode);
        Assert.False(validate["valid"].GetBoolean());
        Assert.Equal("COUPON_INVALID", validate["code"].GetString());
    }

    [Fact]
    public async Task A_platform_coupon_for_no_clinic_is_refused()
    {
        Enable(FeatureKeys.Promotions);
        var console = await ConsoleAsync();
        var refused = await console.PostAsync("/api/v1/console/platform-coupons", Body("NOCLINIC", b =>
        {
            b["appliesToAllClinics"] = false;
            b["clinicIds"] = Array.Empty<Guid>();
        }));
        Assert.Equal(400, refused.StatusCode);
    }

    [Fact]
    public async Task A_clinic_code_wins_over_a_platform_code_and_only_one_discount_applies()
    {
        Enable(FeatureKeys.Promotions);
        await NewPlatformCouponAsync("SHARED");
        // The clinic made its own code with the same text, worth more than the platform's ten percent.
        await NewCouponAsync("SHARED", "Fixed", 50);

        var patient = await World.NewPatientAsync();
        var validate = await patient.PostAsync("/api/v1/coupons/validate", new { code = "SHARED", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.True(validate["valid"].GetBoolean());
        // The clinic's fifty, not the platform's ten percent on top of it.
        Assert.Equal(50m, validate["discountEgp"].GetDecimal());
    }

    [Fact]
    public async Task A_platform_coupon_is_honoured_where_the_promotions_switch_is_off_and_a_clinic_coupon_is_not()
    {
        // Made while the clinic's promotions are on, then the clinic turns its own offers off.
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("CLINICONLY");
        await NewPlatformCouponAsync("PLATFORM10");
        Disable(FeatureKeys.Promotions);

        var patient = await World.NewPatientAsync();
        var clinicCoupon = await patient.PostAsync("/api/v1/coupons/validate", new { code = "CLINICONLY", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.Equal(403, clinicCoupon.StatusCode);

        // The platform pays for its own campaign, so its code still works at that clinic.
        var platformCoupon = await patient.PostAsync("/api/v1/coupons/validate", new { code = "PLATFORM10", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.Equal(200, platformCoupon.StatusCode);
        Assert.True(platformCoupon["valid"].GetBoolean());
    }

    [Fact]
    public async Task The_settlement_report_counts_the_platforms_own_redemptions_only()
    {
        Enable(FeatureKeys.Promotions);
        var console = await NewPlatformCouponAsync("PLATFORM10");
        await NewCouponAsync("CLINIC10");

        var patient = await World.NewPatientAsync();
        var platformBooking = await patient.PostAsync("/api/v1/appointments", new
        {
            slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id,
            serviceId = Service.Id,
            couponCode = "PLATFORM10",
        });
        Assert.Equal(201, platformBooking.StatusCode);

        var clinicPatient = await World.NewPatientAsync();
        var clinicBooking = await clinicPatient.PostAsync("/api/v1/appointments", new
        {
            slotId = (await SlotAsync(TimeSpan.FromDays(3))).Id,
            serviceId = Service.Id,
            couponCode = "CLINIC10",
        });
        Assert.Equal(201, clinicBooking.StatusCode);

        var today = ClinicTime.LocalDate(Now, Cairo);
        var report = await console.GetAsync($"/api/v1/console/platform-coupons/settlement?from={today.AddDays(-1):yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, report.StatusCode);
        var codes = report.Body.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("code").GetString()!).ToList();
        Assert.Contains("PLATFORM10", codes);
        Assert.DoesNotContain("CLINIC10", codes);
        Assert.Equal(1, report.Body.GetProperty("redemptions").GetInt32());
        Assert.Equal(Math.Round((Service.PriceEgp ?? 0m) * 0.10m, 2, MidpointRounding.AwayFromZero), report.Body.GetProperty("discountEgp").GetDecimal());
    }
}
