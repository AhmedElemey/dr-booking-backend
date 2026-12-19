using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 3 of the clinic requests, second half: the chart knows which treatment a tooth entry is and what it cost. The
// price is stored with the entry, so changing the clinic's price list later never rewrites work already planned.
public class ToothProcedurePriceTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Guid PatientId, Guid ProcedureId)> WorldWithPriceAsync(decimal price = 350m)
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(2)));
        var created = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "حشو", nameEn = "Filling", priceEgp = price });
        Assert.Equal(201, created.StatusCode);
        return (patient.User!.Id, created.Id);
    }

    private Task<ToothEntryDtoResponse> EntryAsync(Guid id) =>
        World.WithDbAsync(async d =>
        {
            var e = await d.ToothEntries.AsNoTracking().SingleAsync(t => t.Id == id);
            return new ToothEntryDtoResponse(e.ProcedureId, e.PriceEgp);
        });

    private sealed record ToothEntryDtoResponse(Guid? ProcedureId, decimal? PriceEgp);

    // Ahmed, Dec 19, 2026: a treatment the clinic switched off its price list cannot be put on a new tooth, the same
    // rule the treatment plan follows. What is already on a chart stays exactly as it was.
    [Fact]
    public async Task A_switched_off_treatment_is_refused_on_a_new_tooth_and_old_entries_stay()
    {
        var (patientId, procedureId) = await WorldWithPriceAsync(350m);

        // One entry while the treatment is still on the list: that row is history from here on.
        var kept = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{patientId}/chart",
            new { tooth = 46, condition = "Filling", procedureId });
        Assert.Equal(201, kept.StatusCode);

        var switchedOff = await ClinicAdmin.PutAsync($"/api/v1/dashboard/procedures/{procedureId}", new { isActive = false });
        Assert.Equal(200, switchedOff.StatusCode);

        var refused = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{patientId}/chart",
            new { tooth = 47, condition = "Filling", procedureId });
        Assert.Equal(400, refused.StatusCode);
        Assert.Equal("VALIDATION_FAILED", refused.Code);

        // The row written before the switch is still there, with its treatment and its price.
        var chart = await DoctorSession.GetAsync($"/api/v1/dashboard/patients/{patientId}/chart");
        Assert.Equal(200, chart.StatusCode);
        var row = Assert.Single(chart["entries"].EnumerateArray());
        Assert.Equal(procedureId, row.GetProperty("procedureId").GetGuid());
        Assert.Equal(350m, row.GetProperty("priceEgp").GetDecimal());
    }

    [Fact]
    public async Task A_tooth_entry_keeps_the_price_of_the_line_it_was_written_with()
    {
        var (patientId, procedureId) = await WorldWithPriceAsync(350m);

        var created = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{patientId}/chart",
            new { tooth = 46, condition = "Filling", procedureId });

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(procedureId, created["procedureId"].GetGuid());
        // The dashboard session reads Arabic, so the name comes back as the clinic wrote it in Arabic.
        Assert.Equal("حشو", created["procedureName"].GetString());
        Assert.Equal(350m, created["priceEgp"].GetDecimal());
    }

    // The whole point of the snapshot: the clinic raises its prices, and the work already planned keeps its own.
    [Fact]
    public async Task A_later_price_change_does_not_rewrite_an_old_entry()
    {
        var (patientId, procedureId) = await WorldWithPriceAsync(350m);
        var created = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{patientId}/chart",
            new { tooth = 46, condition = "Filling", procedureId });
        Assert.Equal(201, created.StatusCode);

        Assert.Equal(200, (await ClinicAdmin.PutAsync($"/api/v1/dashboard/procedures/{procedureId}", new { priceEgp = 500 })).StatusCode);

        var stored = await EntryAsync(created.Id);
        Assert.Equal(350m, stored.PriceEgp);
        var reloaded = await DoctorSession.GetAsync($"/api/v1/dashboard/patients/{patientId}/chart");
        Assert.Equal(350m, Assert.Single(reloaded.Body.GetProperty("entries").EnumerateArray()).GetProperty("priceEgp").GetDecimal());
    }

    [Fact]
    public async Task A_line_from_another_clinic_is_refused()
    {
        Enable(FeatureKeys.PatientRecords);
        var other = await World.NewClinicAsync();
        var foreign = await World.WithDbAsync(async d =>
        {
            var row = new ClinicProcedure { ClinicId = other.Id, NameAr = "خلع", NameEn = "Extraction", PriceEgp = 400m };
            d.ClinicProcedures.Add(row);
            await d.SaveChangesAsync();
            return row;
        });
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(2)));

        var refused = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{patient.User!.Id}/chart",
            new { tooth = 36, condition = "Extracted", procedureId = foreign.Id });

        Assert.Equal(400, refused.StatusCode);
        Assert.Equal("VALIDATION_FAILED", refused.Code);
    }

    [Fact]
    public async Task An_entry_without_a_line_carries_no_price()
    {
        var (patientId, _) = await WorldWithPriceAsync();

        var created = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patientId}/chart", new { tooth = 11, condition = "Caries" });

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, created["procedureId"].ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, created["priceEgp"].ValueKind);
    }

    // Picking a different line brings that line's price; clearing the line clears the price with it.
    [Fact]
    public async Task Changing_the_line_takes_its_price_and_clearing_it_clears_the_price()
    {
        var (patientId, procedureId) = await WorldWithPriceAsync(350m);
        var created = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{patientId}/chart",
            new { tooth = 46, condition = "Filling", procedureId });

        var other = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "عصب", nameEn = "Root canal", priceEgp = 900 });
        var switched = await DoctorSession.PutAsync(
            $"/api/v1/dashboard/chart/{created.Id}",
            new { tooth = 46, condition = "RootCanal", procedureId = other.Id });
        Assert.Equal(200, switched.StatusCode);
        Assert.Equal(900m, switched["priceEgp"].GetDecimal());

        var cleared = await DoctorSession.PutAsync(
            $"/api/v1/dashboard/chart/{created.Id}",
            new { tooth = 46, condition = "RootCanal", procedureId = (Guid?)null });
        Assert.Equal(200, cleared.StatusCode);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, cleared["priceEgp"].ValueKind);
    }
}
