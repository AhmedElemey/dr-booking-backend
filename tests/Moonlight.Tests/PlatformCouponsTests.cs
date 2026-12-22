using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A platform coupon is the platform's own campaign: one code that works across clinics, funded by whoever the console says,
// with one platform-wide cap. A code is one code across the platform, so no clinic can run a coupon under a code the
// platform already uses, and the platform cannot take a clinic's code either.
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
    public async Task A_platform_coupon_defaults_to_the_clinic_funding_the_discount()
    {
        Enable(FeatureKeys.Promotions);
        var console = await NewPlatformCouponAsync("DEFAULTFUND");
        var row = (await console.GetAsync("/api/v1/console/platform-coupons")).Body.GetProperty("items").EnumerateArray()
            .Single(c => c.GetProperty("code").GetString() == "DEFAULTFUND");
        // The platform runs the code; who pays for the discount is an explicit choice, and it defaults to the clinic.
        Assert.Equal("Clinic", row.GetProperty("funding").GetString());

        var platform = await NewPlatformCouponAsync("PLATFORMFUND", b => b["funding"] = "Platform");
        var paid = (await platform.GetAsync("/api/v1/console/platform-coupons")).Body.GetProperty("items").EnumerateArray()
            .Single(c => c.GetProperty("code").GetString() == "PLATFORMFUND");
        Assert.Equal("Platform", paid.GetProperty("funding").GetString());
    }

    [Fact]
    public async Task A_code_a_clinic_already_uses_is_a_conflict_on_the_platform_and_the_other_way_round()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("CLINICOWNS");

        // The clinic has the code, so the platform cannot take it.
        var console = await ConsoleAsync();
        var taken = await console.PostAsync("/api/v1/console/platform-coupons", Body("CLINICOWNS"));
        Assert.True(taken.StatusCode == 409, $"the platform took a clinic's code: {taken.StatusCode} {taken.Body}");
        Assert.Equal("COUPON_CODE_TAKEN", taken.Body.GetProperty("code").GetString());

        // And a code the platform runs is not a clinic's to take either.
        await NewPlatformCouponAsync("PLATFORMOWNS");
        var clinicTakes = await ClinicAdmin.PostAsync("/api/v1/dashboard/coupons", new Dictionary<string, object?>
        {
            ["code"] = "PLATFORMOWNS",
            ["titleAr"] = "خصم",
            ["titleEn"] = "Discount",
            ["discountType"] = "Percent",
            ["value"] = 5,
            ["validFrom"] = ClinicTime.LocalDate(Now, Cairo).ToString("yyyy-MM-dd"),
            ["validTo"] = ClinicTime.LocalDate(Now, Cairo).AddDays(30).ToString("yyyy-MM-dd"),
            ["perPatientLimit"] = 1,
            ["isPublic"] = true,
            ["isActive"] = true,
        });
        Assert.True(clinicTakes.StatusCode == 409, $"a clinic took the platform's code: {clinicTakes.StatusCode} {clinicTakes.Body}");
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
    public async Task A_platform_coupon_is_honoured_where_the_promotions_switch_is_off_and_a_clinic_coupon_is_not()
    {
        // Made while the clinic's promotions are on, then the clinic turns its own offers off.
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("CLINICONLY");
        // Funded by the platform: that is the case Claude's decision carves out of the clinic's switch.
        await NewPlatformCouponAsync("PLATFORM10", b => b["funding"] = "Platform");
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
        var console = await NewPlatformCouponAsync("PLATFORM10", b => b["funding"] = "Platform");
        await NewCouponAsync("CLINIC10");

        var patient = await World.NewPatientAsync();
        var platformSlot = await SlotAsync(TimeSpan.FromDays(2));
        var platformBooking = await patient.PostAsync("/api/v1/appointments", new
        {
            slotId = platformSlot.Id,
            serviceId = Service.Id,
            couponCode = "PLATFORM10",
        });
        Assert.Equal(201, platformBooking.StatusCode);
        // The platform pays for visits that happened: this one starts and the clinic completes it. A visit cannot be
        // completed before its slot starts, so the clock moves to the slot it was booked into.
        Factory.Clock.Advance(platformSlot.StartsAt - Now + TimeSpan.FromMinutes(5));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(platformBooking.Id)}/complete")).StatusCode);

        var clinicPatient = await World.NewPatientAsync();
        var clinicSlot = await SlotAsync(TimeSpan.FromDays(1));
        var clinicBooking = await clinicPatient.PostAsync("/api/v1/appointments", new
        {
            slotId = clinicSlot.Id,
            serviceId = Service.Id,
            couponCode = "CLINIC10",
        });
        Assert.Equal(201, clinicBooking.StatusCode);
        Factory.Clock.Advance(clinicSlot.StartsAt - Now + TimeSpan.FromMinutes(5));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(clinicBooking.Id)}/complete")).StatusCode);

        // The clock has moved days to reach those slots, so the console session is signed in again the way a real one would be.
        console = await ConsoleAsync();

        // A visit that was booked and confirmed but never completed is not the platform's to pay for.
        var pendingPatient = await World.NewPatientAsync();
        var pendingSlot = await SlotAsync(TimeSpan.FromDays(2));
        var pending = await pendingPatient.PostAsync("/api/v1/appointments", new
        {
            slotId = pendingSlot.Id,
            serviceId = Service.Id,
            couponCode = "PLATFORM10",
        });
        Assert.Equal(201, pending.StatusCode);

        var today = ClinicTime.LocalDate(Now, Cairo);
        // A week back, so the window covers the day the platform visit was completed however the slots fell.
        var report = await console.GetAsync($"/api/v1/console/platform-coupons/settlement?from={today.AddDays(-7):yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, report.StatusCode);
        var codes = report.Body.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("code").GetString()!).ToList();
        Assert.Contains("PLATFORM10", codes);
        Assert.DoesNotContain("CLINIC10", codes);
        // Only the completed visit is on the bill, so the pending one adds nothing.
        Assert.Equal(1, report.Body.GetProperty("redemptions").GetInt32());
        Assert.Equal(Math.Round((Service.PriceEgp ?? 0m) * 0.10m, 2, MidpointRounding.AwayFromZero), report.Body.GetProperty("discountEgp").GetDecimal());
    }

    [Fact]
    public async Task A_code_already_in_use_is_refused_on_the_code_field_so_the_console_can_show_it()
    {
        Enable(FeatureKeys.Promotions);
        await NewPlatformCouponAsync("FIELDCODE");
        var console = await ConsoleAsync();

        var refused = await console.PostAsync("/api/v1/console/platform-coupons", Body("FIELDCODE"));

        // The conflict keeps its own code, but it also names the field: the console puts the reason under the input named
        // by the key, and a bare 409 left the supervisor with a generic toast (Ahmed, Dec 22, 2026).
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("COUPON_CODE_TAKEN", refused.Body.GetProperty("code").GetString());
        Assert.Contains("already in use", refused.Body.GetProperty("errors").GetProperty("code")[0].GetString()!);
    }

    [Fact]
    public async Task A_coupon_whose_dates_run_backwards_is_refused_on_the_date_field()
    {
        Enable(FeatureKeys.Promotions);
        var console = await ConsoleAsync();
        var today = ClinicTime.LocalDate(Now, Cairo);

        var refused = await console.PostAsync("/api/v1/console/platform-coupons", Body("BACKWARDS", b =>
        {
            b["validFrom"] = today.ToString("yyyy-MM-dd");
            b["validTo"] = today.AddDays(-3).ToString("yyyy-MM-dd");
        }));

        Assert.Equal(400, refused.StatusCode);
        Assert.Equal("VALIDATION_FAILED", refused.Body.GetProperty("code").GetString());
        Assert.Contains("must not be before", refused.Body.GetProperty("errors").GetProperty("validTo")[0].GetString()!);
    }

    [Fact]
    public async Task A_settlement_range_that_ends_before_it_starts_is_refused_on_the_to_field()
    {
        var console = await ConsoleAsync();
        var today = ClinicTime.LocalDate(Now, Cairo);

        var refused = await console.GetAsync(
            $"/api/v1/console/platform-coupons/settlement?from={today:yyyy-MM-dd}&to={today.AddDays(-1):yyyy-MM-dd}");

        Assert.Equal(400, refused.StatusCode);
        Assert.Equal("VALIDATION_FAILED", refused.Body.GetProperty("code").GetString());
        Assert.Contains("must not be before", refused.Body.GetProperty("errors").GetProperty("to")[0].GetString()!);
    }
}
