using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Ahmed, Dec 13, 2026: coupons, recall campaigns and doctor services become clinic-admin only. A non-admin receptionist
// could create all three (each POST answered 201 for a ClinicStaff session). Everything else reception writes today -
// clinic settings, holidays, working-hour templates and the slot bulk create - stays available to staff, and every read
// of these three lists stays open to staff.
public class CatalogWritePermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Dictionary<string, object?> Coupon(string code) => new()
    {
        ["code"] = code,
        ["titleAr"] = "خصم",
        ["titleEn"] = "Discount",
        ["discountType"] = "Percent",
        ["value"] = 10,
        ["validFrom"] = ClinicTime.LocalDate(Now, Cairo).AddDays(-1).ToString("yyyy-MM-dd"),
        ["validTo"] = ClinicTime.LocalDate(Now, Cairo).AddDays(30).ToString("yyyy-MM-dd"),
    };

    private static Dictionary<string, object?> Campaign(string name) => new()
    {
        ["name"] = name,
        ["messageAr"] = "رسالة",
        ["messageEn"] = "message",
        ["channel"] = "WhatsApp",
        ["monthsSinceLastVisit"] = 6,
        ["mode"] = "OneOff",
    };

    private static Dictionary<string, object?> ServiceBody => new() { ["nameAr"] = "تنظيف", ["nameEn"] = "Cleaning", ["durationMinutes"] = 30 };

    [Fact]
    public async Task Reception_and_a_doctor_cannot_write_a_coupon_a_campaign_or_a_service()
    {
        Enable(FeatureKeys.Promotions, FeatureKeys.RecallCampaigns);
        var coupon = await NewCouponAsync("ADMIN1");
        var campaign = await ClinicAdmin.PostAsync("/api/v1/dashboard/recall-campaigns", Campaign("c1"));
        Assert.Equal(201, campaign.StatusCode);
        var service = await ClinicAdmin.PostAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/services", ServiceBody);
        Assert.Equal(201, service.StatusCode);

        var before = await CountsAsync();
        foreach (var session in new[] { Staff, DoctorSession })
        {
            var createdCoupon = await session.PostAsync("/api/v1/dashboard/coupons", Coupon($"X{Guid.NewGuid():N}"[..8].ToUpperInvariant()));
            Assert.Equal(403, createdCoupon.StatusCode);
            Assert.Equal(ErrorCodes.Forbidden, createdCoupon.Code);

            Assert.Equal(403, (await session.PutAsync($"/api/v1/dashboard/coupons/{coupon}", Coupon("ADMIN2"))).StatusCode);
            Assert.Equal(403, (await session.DeleteAsync($"/api/v1/dashboard/coupons/{coupon}")).StatusCode);

            var createdCampaign = await session.PostAsync("/api/v1/dashboard/recall-campaigns", Campaign("c2"));
            Assert.Equal(403, createdCampaign.StatusCode);
            Assert.Equal(403, (await session.PutAsync($"/api/v1/dashboard/recall-campaigns/{campaign.Id}", Campaign("c3"))).StatusCode);
            Assert.Equal(403, (await session.PostAsync($"/api/v1/dashboard/recall-campaigns/{campaign.Id}/send-now")).StatusCode);
            Assert.Equal(403, (await session.DeleteAsync($"/api/v1/dashboard/recall-campaigns/{campaign.Id}")).StatusCode);

            var createdService = await session.PostAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/services", ServiceBody);
            Assert.Equal(403, createdService.StatusCode);
            Assert.Equal(403, (await session.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/services/{service.Id}", Service)).StatusCode);
            Assert.Equal(403, (await session.DeleteAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/services/{service.Id}")).StatusCode);
        }

        // Nothing of the refused writes landed: the same rows as before the two sessions tried.
        Assert.Equal(before, await CountsAsync());
    }

    private Task<(int Coupons, int Campaigns, int Services)> CountsAsync() => World.WithDbAsync(async d => (
        await d.Coupons.CountAsync(c => c.ClinicId == Clinic.Id),
        await d.RecallCampaigns.CountAsync(c => c.ClinicId == Clinic.Id),
        await d.Services.CountAsync(s => s.DoctorId == Doctor.Id && s.IsActive)));

    [Fact]
    public async Task The_clinic_admin_writes_them_and_reception_still_reads_the_lists()
    {
        Enable(FeatureKeys.Promotions, FeatureKeys.RecallCampaigns);
        await NewCouponAsync("ADMIN1");
        var campaign = await ClinicAdmin.PostAsync("/api/v1/dashboard/recall-campaigns", Campaign("c1"));
        Assert.Equal(201, campaign.StatusCode);
        var service = await ClinicAdmin.PostAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/services", ServiceBody);
        Assert.Equal(201, service.StatusCode);

        Assert.Equal(200, (await Staff.GetAsync("/api/v1/dashboard/coupons")).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync("/api/v1/dashboard/recall-campaigns")).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/services")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"/api/v1/dashboard/recall-campaigns/{campaign.Id}/preview")).StatusCode);
    }

    // The other side of the split, so a later change cannot quietly take these away from reception.
    [Fact]
    public async Task Clinic_settings_holidays_templates_and_slot_bulk_create_stay_available_to_staff()
    {
        Enable(FeatureKeys.HolidayCalendar, FeatureKeys.WorkingHoursTemplates);

        var clinic = await Staff.PutAsync("/api/v1/dashboard/clinic", new
        {
            nameAr = "عيادة",
            nameEn = "Clinic",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Cairo",
            phone = "+20221111111",
        });
        Assert.Equal(200, clinic.StatusCode);

        var holiday = await Staff.PostAsync("/api/v1/dashboard/holidays", new
        {
            date = ClinicTime.LocalDate(Now, Cairo).AddDays(20).ToString("yyyy-MM-dd"),
            nameAr = "عطلة",
            nameEn = "Holiday",
        });
        Assert.Equal(201, holiday.StatusCode);

        var template = await Staff.PostAsync("/api/v1/dashboard/working-hours-templates", new
        {
            name = "Week",
            slotMinutes = 30,
            rules = new[] { new { dayOfWeek = "Sunday", start = "09:00", end = "17:00" } },
        });
        Assert.Equal(201, template.StatusCode);

        var bulk = await Staff.PostAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/slots/bulk", new
        {
            fromDate = ClinicTime.LocalDate(Now, Cairo).AddDays(30).ToString("yyyy-MM-dd"),
            toDate = ClinicTime.LocalDate(Now, Cairo).AddDays(31).ToString("yyyy-MM-dd"),
            daysOfWeek = new[] { "Sunday", "Monday" },
            startTime = "09:00",
            endTime = "12:00",
            slotMinutes = 30,
        });
        Assert.Equal(200, bulk.StatusCode);
    }
}
