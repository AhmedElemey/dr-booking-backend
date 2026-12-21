using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.ClinicReports;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Patient reports about a clinic (Ahmed, Dec 21, 2026): the patient reports, the platform reads it in the console, and the
// clinic is never told. One report per patient per clinic per week (weeks start on Saturday, Cairo time), five reports a
// day across every clinic, and no dashboard route, screen or export anywhere near it.
public class ClinicReportTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Console = "/api/v1/console/reports";

    // The console's counters count every report in the database, so each test gets its own.
    protected override bool IsolatedDatabase => true;

    private Task<Resp> ReportAsync(Session patient, Clinic clinic, string reason = "LongWait", string? details = null) =>
        patient.PostAsync($"/api/v1/clinics/{clinic.Slug}/reports", new { reason, details });

    private async Task<Session> ConsoleAsync() => await World.LoginAsync(await World.NewAdminAsync());

    // A report from an earlier day or week, written straight to the table: the cap and the weekly rule are about dates.
    private Task SeedAsync(Session patient, Clinic clinic, int daysAgo, int weeksAgo) =>
        World.WithDbAsync(async d =>
        {
            d.ClinicReports.Add(new ClinicReport
            {
                ClinicId = clinic.Id,
                PatientUserId = patient.User!.Id,
                Reason = ClinicReportReason.LongWait,
                Status = ClinicReportStatus.New,
                WeekStart = ClinicReportService.WeekStartOf(Now).AddDays(-7 * weeksAgo),
                CreatedAt = Now.AddDays(-daysAgo),
            });
            await d.SaveChangesAsync();
            return 0;
        });

    private Task<List<ClinicReport>> RowsAsync(Guid patientUserId) =>
        World.WithDbAsync(d => d.ClinicReports.AsNoTracking().Where(r => r.PatientUserId == patientUserId).OrderBy(r => r.CreatedAt).ToListAsync());

    [Fact]
    public async Task A_report_is_written_once_and_the_patient_is_told_nothing_else()
    {
        Enable(FeatureKeys.ClinicReports);
        var patient = await World.NewPatientAsync();

        var sent = await ReportAsync(patient, Clinic, "StaffTreatment", "الاستقبال اتكلم بشكل وحش");
        Assert.Equal(201, sent.StatusCode);
        Assert.True(sent["received"].GetBoolean());

        // The row carries the reason, the words and the Saturday that starts this week; it starts its life as New.
        var row = Assert.Single(await RowsAsync(patient.User!.Id));
        Assert.Equal(Clinic.Id, row.ClinicId);
        Assert.Equal(ClinicReportReason.StaffTreatment, row.Reason);
        Assert.Equal("الاستقبال اتكلم بشكل وحش", row.Details);
        Assert.Equal(ClinicReportStatus.New, row.Status);
        Assert.Equal(ClinicReportService.WeekStartOf(Now), row.WeekStart);
        Assert.Equal(DayOfWeek.Saturday, row.WeekStart.DayOfWeek);
        Assert.Null(row.HandledByPlatformAdminId);

        // The console reads it, with who reported: that pair exists nowhere else.
        var console = await ConsoleAsync();
        var list = await console.GetAsync($"{Console}?status=New");
        Assert.Equal(200, list.StatusCode);
        var listed = Assert.Single(list.Body.GetProperty("items").EnumerateArray());
        Assert.Equal(row.Id, listed.GetProperty("id").GetGuid());
        Assert.Equal("مريض اختبار", listed.GetProperty("patientName").GetString());
        Assert.Equal(patient.User!.Phone, listed.GetProperty("patientPhone").GetString());
        Assert.Equal("StaffTreatment", listed.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task One_report_per_patient_per_clinic_per_week_and_a_new_week_opens_again()
    {
        Enable(FeatureKeys.ClinicReports);
        var patient = await World.NewPatientAsync();
        var other = await World.NewClinicAsync("Other");

        Assert.Equal(201, (await ReportAsync(patient, Clinic)).StatusCode);

        var again = await ReportAsync(patient, Clinic, "LongWait");
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("REPORT_ALREADY_SENT", again.Code);

        // The week is per clinic: the same patient may report another clinic in the same week.
        Assert.Equal(201, (await ReportAsync(patient, other)).StatusCode);

        // Next week the same clinic is open again.
        Factory.Clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(201, (await ReportAsync(patient, Clinic)).StatusCode);
        Assert.Equal(3, (await RowsAsync(patient.User!.Id)).Count);
    }

    [Fact]
    public async Task Two_patients_may_report_the_same_clinic_in_the_same_week()
    {
        Enable(FeatureKeys.ClinicReports);
        var first = await World.NewPatientAsync();
        var second = await World.NewPatientAsync();

        Assert.Equal(201, (await ReportAsync(first, Clinic)).StatusCode);
        Assert.Equal(201, (await ReportAsync(second, Clinic)).StatusCode);

        // The week holds one report per patient, not one per clinic.
        Assert.Single(await RowsAsync(first.User!.Id));
        Assert.Single(await RowsAsync(second.User!.Id));
    }

    [Fact]
    public async Task Five_reports_a_day_across_every_clinic_and_no_more()
    {
        Enable(FeatureKeys.ClinicReports);
        var patient = await World.NewPatientAsync();

        // Five reports already sent today, in earlier weeks at this clinic.
        for (var week = 1; week <= 5; week++)
        {
            await SeedAsync(patient, Clinic, daysAgo: 0, weeksAgo: week);
        }

        var refused = await ReportAsync(patient, Clinic);
        Assert.Equal(429, refused.StatusCode);
        Assert.Equal("REPORT_DAILY_LIMIT", refused.Code);
        Assert.Equal(5, (await RowsAsync(patient.User!.Id)).Count);
    }

    [Fact]
    public async Task Reports_from_an_earlier_day_do_not_count_against_today()
    {
        Enable(FeatureKeys.ClinicReports);
        var patient = await World.NewPatientAsync();
        for (var week = 1; week <= 5; week++)
        {
            await SeedAsync(patient, Clinic, daysAgo: 1, weeksAgo: week);
        }

        Assert.Equal(201, (await ReportAsync(patient, Clinic)).StatusCode);
    }

    [Fact]
    public async Task The_switch_is_off_by_default_and_only_a_patient_sends_one()
    {
        var patient = await World.NewPatientAsync();

        // Off: the switch answers before anything else, and the apps show no link at all.
        var off = await ReportAsync(patient, Clinic);
        Assert.Equal(403, off.StatusCode);
        Assert.Equal("FEATURE_DISABLED", off.Code);
        Assert.Equal(FeatureKeys.ClinicReports, off["feature"].GetString());

        Enable(FeatureKeys.ClinicReports);
        Assert.Equal(201, (await ReportAsync(patient, Clinic)).StatusCode);

        // The desk and the doctor have no way to report: this is the patient's own word about the clinic.
        Assert.Equal(403, (await ReportAsync(Staff, Clinic)).StatusCode);
        Assert.Equal(403, (await ReportAsync(DoctorSession, Clinic)).StatusCode);
        Assert.Equal(401, (await World.Anonymous().PostAsync($"/api/v1/clinics/{Clinic.Slug}/reports", new { reason = "LongWait" })).StatusCode);
    }

    [Fact]
    public async Task The_reason_comes_from_the_list_and_anything_else_needs_words()
    {
        Enable(FeatureKeys.ClinicReports);
        var patient = await World.NewPatientAsync();

        Assert.Equal(400, (await ReportAsync(patient, Clinic, "SomethingElse")).StatusCode);
        Assert.Equal(400, (await ReportAsync(patient, Clinic, "6")).StatusCode);
        Assert.Equal(400, (await ReportAsync(patient, Clinic, "Other")).StatusCode);
        Assert.Equal(400, (await ReportAsync(patient, Clinic, "LongWait", new string('x', 1001))).StatusCode);
        Assert.Equal(404, (await patient.PostAsync("/api/v1/clinics/no-such-clinic/reports", new { reason = "LongWait" })).StatusCode);
        Assert.Empty(await RowsAsync(patient.User!.Id));

        // "Something else" with the patient's own words is a report like any other.
        Assert.Equal(201, (await ReportAsync(patient, Clinic, "Other", "الأسعار مختلفة")).StatusCode);

        // A clinic that is not on the platform has no page to report.
        var hidden = await World.NewClinicAsync("Hidden", active: false);
        Assert.Equal(404, (await ReportAsync(patient, hidden, "LongWait")).StatusCode);
    }

    [Fact]
    public async Task The_console_reads_a_report_and_moves_it_through_its_states()
    {
        Enable(FeatureKeys.ClinicReports);
        var patient = await World.NewPatientAsync();
        Assert.Equal(201, (await ReportAsync(patient, Clinic, "PriceDifferent", "دفعت أكتر من المعلن")).StatusCode);
        var id = (await RowsAsync(patient.User!.Id)).Single().Id;

        var console = await ConsoleAsync();

        var counts = await console.GetAsync($"{Console}/counts");
        Assert.Equal(200, counts.StatusCode);
        Assert.Equal(1, counts["new"].GetInt32());
        Assert.Equal(1, counts["total"].GetInt32());

        var detail = await console.GetAsync($"{Console}/{id}");
        Assert.Equal(200, detail.StatusCode);
        Assert.Equal("PriceDifferent", detail["reason"].GetString());
        Assert.Equal(Clinic.NameAr, detail["clinicNameAr"].GetString());
        Assert.Equal(patient.User!.Phone, detail["patientPhone"].GetString());

        var moved = await console.PostAsync($"{Console}/{id}/status", new { status = "Reviewed", note = "اتكلمنا مع العيادة" });
        Assert.Equal(200, moved.StatusCode);
        Assert.Equal("Reviewed", moved["status"].GetString());
        Assert.Equal("اتكلمنا مع العيادة", moved["internalNote"].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.String, moved["handledAt"].ValueKind);
        Assert.False(string.IsNullOrEmpty(moved["handledBy"].GetString()));

        // Every move is one row in the console's audit trail, with both states.
        var audit = await World.WithDbAsync(d => d.ConsoleAuditEntries.AsNoTracking()
            .Where(a => a.Action == "clinicReport.status" && a.ClinicId == Clinic.Id)
            .ToListAsync());
        var entry = Assert.Single(audit);
        Assert.Contains("\"from\":\"New\"", entry.DetailsJson);
        Assert.Contains("\"to\":\"Reviewed\"", entry.DetailsJson);

        // Closed is a state of its own, and an unknown state is refused with the field named.
        Assert.Equal(200, (await console.PostAsync($"{Console}/{id}/status", new { status = "Closed" })).StatusCode);
        Assert.Equal(400, (await console.PostAsync($"{Console}/{id}/status", new { status = "Archived" })).StatusCode);
        Assert.Equal(404, (await console.PostAsync($"{Console}/{Guid.NewGuid()}/status", new { status = "Closed" })).StatusCode);

        // A clinic can no longer read its own report back: the console is the only reader.
        Assert.Equal(1, (await console.GetAsync($"{Console}?status=Closed")).Body.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task There_is_no_dashboard_route_for_reports_at_all()
    {
        Enable(FeatureKeys.ClinicReports);
        var patient = await World.NewPatientAsync();
        Assert.Equal(201, (await ReportAsync(patient, Clinic)).StatusCode);
        var id = (await RowsAsync(patient.User!.Id)).Single().Id;

        // Not the list, not one report, not by id: nothing of this table is reachable with a clinic's own token.
        Assert.Equal(404, (await ClinicAdmin.GetAsync("/api/v1/dashboard/clinic-reports")).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.GetAsync($"/api/v1/dashboard/clinic-reports/{id}")).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.GetAsync("/api/v1/dashboard/reports/clinic-reports")).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.GetAsync($"/api/v1/dashboard/patient-reports/{id}")).StatusCode);
        Assert.Equal(404, (await Staff.GetAsync("/api/v1/dashboard/clinic-reports")).StatusCode);
        Assert.Equal(404, (await ClinicAdmin.PostAsync($"/api/v1/dashboard/clinic-reports/{id}/status", new { status = "Closed" })).StatusCode);
    }
}
