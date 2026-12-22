using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A code can be limited to a first booking (Ahmed, Dec 22, 2026): a clinic's code to the first booking at that clinic, a
// platform's to the first booking anywhere, counted per account with the family inside it. A booking that still stands
// counts - upcoming, completed or a no-show - and a cancelled or rejected one does not.
public class FirstBookingCouponTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private object Validate(string code) => new { code, doctorId = Doctor.Id, serviceId = Service.Id };

    private async Task<string?> CodeForAsync(Session patient, string code)
    {
        var validate = await patient.PostAsync("/api/v1/coupons/validate", Validate(code));
        Assert.Equal(200, validate.StatusCode);
        return validate["code"].GetString();
    }

    [Fact]
    public async Task An_account_that_never_booked_gets_the_discount()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("FIRST10", tweak: b => b["firstBookingOnly"] = true);
        var patient = await World.NewPatientAsync();

        var validate = await patient.PostAsync("/api/v1/coupons/validate", Validate("FIRST10"));
        Assert.Equal(200, validate.StatusCode);
        Assert.True(validate["valid"].GetBoolean());
        Assert.Null(validate["code"].GetString());

        var booking = await patient.PostAsync("/api/v1/appointments",
            new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id, serviceId = Service.Id, couponCode = "FIRST10" });
        Assert.Equal(201, booking.StatusCode);
        Assert.True(booking["discountEgp"].GetDecimal() > 0);
    }

    [Fact]
    public async Task An_account_that_booked_here_before_is_refused_on_its_own_code()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("FIRST20", tweak: b => b["firstBookingOnly"] = true);
        var patient = await World.NewPatientAsync();
        Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id })).StatusCode);

        Assert.Equal("COUPON_FIRST_BOOKING_ONLY", await CodeForAsync(patient, "FIRST20"));

        var refused = await patient.PostAsync("/api/v1/appointments",
            new { slotId = (await SlotAsync(TimeSpan.FromDays(3))).Id, couponCode = "FIRST20" });
        Assert.Equal("COUPON_FIRST_BOOKING_ONLY", refused.Code);
    }

    [Fact]
    public async Task A_cancelled_booking_does_not_use_up_the_first_booking()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("FIRST30", tweak: b => b["firstBookingOnly"] = true);
        var patient = await World.NewPatientAsync();
        var first = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id });
        Assert.Equal(201, first.StatusCode);
        Assert.Equal(200, (await patient.PostAsync($"/api/v1/appointments/{first.Id}/cancel", new { reason = "changed my mind" })).StatusCode);

        // The booking is gone, so the account is a first booking again.
        Assert.Null(await CodeForAsync(patient, "FIRST30"));
        // The service names the price the code discounts; without one the doctor has no price and the code has nothing to
        // take a percentage of.
        var booking = await patient.PostAsync("/api/v1/appointments",
            new { slotId = (await SlotAsync(TimeSpan.FromDays(3))).Id, serviceId = Service.Id, couponCode = "FIRST30" });
        Assert.Equal(201, booking.StatusCode);
    }

    [Fact]
    public async Task A_booking_made_for_a_family_member_counts_with_the_account()
    {
        Enable(FeatureKeys.Promotions, FeatureKeys.FamilyAccounts);
        await NewCouponAsync("FIRST40", tweak: b => b["firstBookingOnly"] = true);
        var patient = await World.NewPatientAsync();
        var member = await NewMemberAsync(patient);
        Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments",
            new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id, familyMemberId = member.Id })).StatusCode);

        // The member's visit is the account's first booking, so the account itself is no longer a first booking.
        Assert.Equal("COUPON_FIRST_BOOKING_ONLY", await CodeForAsync(patient, "FIRST40"));
    }

    [Fact]
    public async Task A_clinic_code_looks_at_its_own_clinic_and_a_platform_code_at_every_clinic()
    {
        Enable(FeatureKeys.Promotions);
        await NewCouponAsync("CLINICFIRST", tweak: b => b["firstBookingOnly"] = true);
        var console = await World.LoginAsync(await World.NewAdminAsync());
        Assert.Equal(200, (await console.PostAsync("/api/v1/console/platform-coupons", new Dictionary<string, object?>
        {
            ["code"] = "PLATFORMFIRST",
            ["titleAr"] = "أول حجز",
            ["titleEn"] = "First booking",
            ["discountType"] = "Percent",
            ["value"] = 10,
            ["validFrom"] = ClinicTime.LocalDate(Now, Cairo).AddDays(-1).ToString("yyyy-MM-dd"),
            ["validTo"] = ClinicTime.LocalDate(Now, Cairo).AddDays(30).ToString("yyyy-MM-dd"),
            ["perPatientLimit"] = 1,
            ["appliesToAllClinics"] = true,
            ["funding"] = "Platform",
            ["firstBookingOnly"] = true,
        })).StatusCode);

        // The account booked somewhere else entirely.
        var patient = await World.NewPatientAsync();
        var otherDoctor = await World.NewDoctorAsync(await World.NewClinicAsync("Other Clinic"));
        Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments",
            new { slotId = (await World.NewSlotAsync(otherDoctor, TimeSpan.FromDays(2))).Id })).StatusCode);

        // A clinic's code is about this clinic, where the account has not booked yet.
        Assert.Null(await CodeForAsync(patient, "CLINICFIRST"));
        // The platform's code is about the whole platform, where it has.
        Assert.Equal("COUPON_FIRST_BOOKING_ONLY", await CodeForAsync(patient, "PLATFORMFIRST"));
    }

    private Dictionary<string, object?> CouponBody(string code, bool? firstBookingOnly)
    {
        var body = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["titleAr"] = "خصم",
            ["titleEn"] = "Discount",
            ["discountType"] = "Percent",
            ["value"] = 10,
            ["validFrom"] = ClinicTime.LocalDate(Now, Cairo).AddDays(-1).ToString("yyyy-MM-dd"),
            ["validTo"] = ClinicTime.LocalDate(Now, Cairo).AddDays(30).ToString("yyyy-MM-dd"),
            ["perPatientLimit"] = 1,
            ["isPublic"] = true,
            ["isActive"] = true,
        };
        if (firstBookingOnly is { } flag)
        {
            body["firstBookingOnly"] = flag;
        }

        return body;
    }

    [Fact]
    public async Task An_update_that_does_not_send_the_flag_leaves_the_clinic_coupon_as_it_was()
    {
        Enable(FeatureKeys.Promotions);
        var id = await NewCouponAsync("KEEPFLAG", tweak: b => b["firstBookingOnly"] = true);

        // The coupon form sends the whole coupon back; a build that predates the field must not switch the rule off.
        var updated = await ClinicAdmin.PutAsync($"/api/v1/dashboard/coupons/{id}", CouponBody("KEEPFLAG", firstBookingOnly: null));

        Assert.Equal(200, updated.StatusCode);
        Assert.True(updated["firstBookingOnly"].GetBoolean());

        // And sending it off still turns it off.
        var cleared = await ClinicAdmin.PutAsync($"/api/v1/dashboard/coupons/{id}", CouponBody("KEEPFLAG", firstBookingOnly: false));
        Assert.Equal(200, cleared.StatusCode);
        Assert.False(cleared["firstBookingOnly"].GetBoolean());
    }

    [Fact]
    public async Task An_update_that_does_not_send_the_flag_leaves_the_platform_coupon_as_it_was()
    {
        var console = await World.LoginAsync(await World.NewAdminAsync());
        var created = await console.PostAsync("/api/v1/console/platform-coupons", new Dictionary<string, object?>
        {
            ["code"] = "PLATFORMKEEP",
            ["titleAr"] = "أول حجز",
            ["titleEn"] = "First booking",
            ["discountType"] = "Percent",
            ["value"] = 10,
            ["validFrom"] = ClinicTime.LocalDate(Now, Cairo).AddDays(-1).ToString("yyyy-MM-dd"),
            ["validTo"] = ClinicTime.LocalDate(Now, Cairo).AddDays(30).ToString("yyyy-MM-dd"),
            ["perPatientLimit"] = 1,
            ["appliesToAllClinics"] = true,
            ["funding"] = "Platform",
            ["firstBookingOnly"] = true,
        });
        Assert.Equal(200, created.StatusCode);

        var updated = await console.PutAsync($"/api/v1/console/platform-coupons/{created.Id}", new Dictionary<string, object?>
        {
            ["code"] = "PLATFORMKEEP",
            ["titleAr"] = "أول حجز",
            ["titleEn"] = "First booking",
            ["discountType"] = "Percent",
            ["value"] = 10,
            ["validFrom"] = ClinicTime.LocalDate(Now, Cairo).AddDays(-1).ToString("yyyy-MM-dd"),
            ["validTo"] = ClinicTime.LocalDate(Now, Cairo).AddDays(30).ToString("yyyy-MM-dd"),
            ["perPatientLimit"] = 1,
            ["appliesToAllClinics"] = true,
            ["funding"] = "Platform",
        });

        Assert.Equal(200, updated.StatusCode);
        Assert.True(updated["firstBookingOnly"].GetBoolean());
    }
}
