using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// Item 3 of the clinic requests: the clinic prices its treatments once, in one list. The doctor reads it, the clinic
// admin changes it, and every change is written down.
public class ProcedurePriceListTests(PostgresFixture db) : Phase2TestBase(db)
{
    // This clinic's rows only: the fixture's second clinic has its own price list, and counting the table would count it.
    private Task<List<ClinicProcedure>> RowsAsync() =>
        World.WithDbAsync(d => d.ClinicProcedures.AsNoTracking().Where(p => p.ClinicId == Clinic.Id).OrderBy(p => p.SortOrder).ToListAsync());

    private Task<List<ClinicAuditEntry>> AuditAsync() =>
        World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.Entity == "clinicProcedure" && a.ClinicId == Clinic.Id).OrderBy(a => a.CreatedAt).ToListAsync());

    [Fact]
    public async Task The_clinic_admin_adds_a_treatment_and_the_whole_clinic_reads_it()
    {
        var created = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "حشو", nameEn = "Filling", priceEgp = 350, sortOrder = 2 });

        Assert.Equal(201, created.StatusCode);
        Assert.Equal("حشو", created["nameAr"].GetString());
        Assert.Equal(350m, created["priceEgp"].GetDecimal());
        Assert.True(created["isActive"].GetBoolean());

        var asDoctor = await DoctorSession.GetAsync("/api/v1/dashboard/procedures");
        Assert.Equal(200, asDoctor.StatusCode);
        var row = Assert.Single(asDoctor.Body.EnumerateArray());
        Assert.Equal("Filling", row.GetProperty("nameEn").GetString());
    }

    // The price list is the clinic's money: a doctor reads it, and only the owner (or an admin he named) changes it.
    [Fact]
    public async Task A_doctor_cannot_change_the_price_list()
    {
        var refused = await DoctorSession.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "خلع", nameEn = "Extraction", priceEgp = 500 });

        Assert.Equal(403, refused.StatusCode);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Reception_cannot_change_the_price_list()
    {
        var refused = await Staff.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "كشف", nameEn = "Check-up", priceEgp = 200 });

        Assert.Equal(403, refused.StatusCode);
    }

    [Fact]
    public async Task A_price_outside_the_allowed_range_is_refused()
    {
        var tooHigh = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "عصب", nameEn = "Root canal", priceEgp = 1_000_001 });
        var negative = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "عصب", nameEn = "Root canal", priceEgp = -1 });
        var noName = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameEn = "Root canal", priceEgp = 900 });

        Assert.Equal(400, tooHigh.StatusCode);
        Assert.Equal("VALIDATION_FAILED", tooHigh.Code);
        Assert.Equal(400, negative.StatusCode);
        Assert.Equal(400, noName.StatusCode);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Changing_a_price_keeps_the_old_one_in_the_audit_trail()
    {
        var created = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "كشف", nameEn = "Check-up", priceEgp = 200 });

        var updated = await ClinicAdmin.PutAsync($"/api/v1/dashboard/procedures/{created.Id}", new { priceEgp = 250 });

        Assert.Equal(200, updated.StatusCode);
        Assert.Equal(250m, updated["priceEgp"].GetDecimal());
        Assert.Equal("كشف", updated["nameAr"].GetString());
        var audit = await AuditAsync();
        Assert.Equal(2, audit.Count);
        Assert.Equal("created", audit[0].Action);
        Assert.Equal("updated", audit[1].Action);
        Assert.Contains("200", audit[1].BeforeJson);
        Assert.Contains("250", audit[1].AfterJson);
    }

    // Taking a treatment off the list keeps the row: an old visit still has to be able to name what was done.
    [Fact]
    public async Task Taking_a_treatment_off_the_list_keeps_the_row()
    {
        var created = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تنظيف", nameEn = "Cleaning", priceEgp = 300 });

        var off = await ClinicAdmin.PutAsync($"/api/v1/dashboard/procedures/{created.Id}", new { isActive = false });

        Assert.Equal(200, off.StatusCode);
        Assert.False(off["isActive"].GetBoolean());
        Assert.Single(await RowsAsync());
        Assert.Single((await ClinicAdmin.GetAsync("/api/v1/dashboard/procedures")).Body.EnumerateArray());
    }

    [Fact]
    public async Task The_list_follows_the_order_the_clinic_set()
    {
        await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "خلع", nameEn = "Extraction", priceEgp = 500, sortOrder = 3 });
        await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "كشف", nameEn = "Check-up", priceEgp = 200, sortOrder = 1 });
        await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "حشو", nameEn = "Filling", priceEgp = 350, sortOrder = 2 });

        var list = await ClinicAdmin.GetAsync("/api/v1/dashboard/procedures");

        Assert.Equal(
            ["Check-up", "Filling", "Extraction"],
            [.. list.Body.EnumerateArray().Select(p => p.GetProperty("nameEn").GetString())]);
    }
}
