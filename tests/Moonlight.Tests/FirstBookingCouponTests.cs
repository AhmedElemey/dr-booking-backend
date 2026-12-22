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
}
