using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// The platform's numbers in the console (F11). Aggregate counts only: no id, no phone, no name of any patient, and the
// response schema is pinned here so a later field that could name one fails this test rather than shipping.
// Every test gets its own database: these are platform-wide totals, so a shared one would count another test's rows.
public class ConsoleStatsTests(PostgresFixture db) : Phase2TestBase(db)
{
    protected override bool IsolatedDatabase => true;

    private const string Stats = "/api/v1/console/stats";

    private DateOnly CairoToday => ClinicTime.LocalDate(Now, Cairo);

    private async Task<Session> ConsoleAdminAsync()
    {
        var admin = await World.NewAdminAsync();
        return await World.LoginAsync(admin);
    }

    private async Task SeedAsync(Guid patientId, AppointmentStatus status, CancelledBy? by, DateTime createdAt, int hoursFromNow)
    {
        var slot = await SlotAsync(TimeSpan.FromHours(hoursFromNow));
        await World.WithDbAsync(async d =>
        {
            d.Appointments.Add(new Appointment
            {
                ClinicId = Clinic.Id,
                SlotId = slot.Id,
                PatientUserId = patientId,
                CreatedByUserId = patientId,
                Status = status,
                CancelledBy = by,
                CreatedAt = createdAt,
            });
            await d.SaveChangesAsync();
            return 0;
        });
    }

    [Fact]
    public async Task The_numbers_match_a_seeded_set_and_the_schema_carries_nothing_about_a_patient()
    {
        var admin = await ConsoleAdminAsync();
        var patient = await World.NewPatientAsync();

        await SeedAsync(patient.User!.Id, AppointmentStatus.Completed, null, Now, 2);
        await SeedAsync(patient.User!.Id, AppointmentStatus.Cancelled, CancelledBy.Patient, Now, 3);
        await SeedAsync(patient.User!.Id, AppointmentStatus.Cancelled, CancelledBy.Clinic, Now, 4);
        await SeedAsync(patient.User!.Id, AppointmentStatus.NoShow, null, Now, 5);

        var day = CairoToday.ToString("yyyy-MM-dd");
        var response = await admin.GetAsync($"{Stats}?from={day}&to={day}");
        Assert.Equal(200, response.StatusCode);

        var totals = response["totals"];
        Assert.Equal(4, totals.GetProperty("bookingsCreated").GetInt32());
        Assert.Equal(1, totals.GetProperty("completed").GetInt32());
        Assert.Equal(1, totals.GetProperty("cancelledByPatient").GetInt32());
        Assert.Equal(1, totals.GetProperty("cancelledByClinic").GetInt32());
        Assert.Equal(1, totals.GetProperty("noShow").GetInt32());
        Assert.Equal(0.5m, totals.GetProperty("noShowRate").GetDecimal());
        Assert.Equal(1, totals.GetProperty("clinicsWithBookings").GetInt32());
        Assert.Equal(1, totals.GetProperty("newPatients").GetInt32());
        Assert.True(totals.GetProperty("publishedDoctorsNow").GetInt32() >= 1);

        var clinic = Assert.Single(response["clinics"].EnumerateArray());
        Assert.Equal(Clinic.Id, clinic.GetProperty("clinicId").GetGuid());
        Assert.Equal(Clinic.NameEn, clinic.GetProperty("nameEn").GetString());
        Assert.Equal(4, clinic.GetProperty("bookingsCreated").GetInt32());
        Assert.Equal(0.5m, clinic.GetProperty("noShowRate").GetDecimal());

        // The exact field lists. A new field, and above all a field that could name a patient, has to be a deliberate
        // change here as well as in the endpoint.
        Assert.Equal(
            new[] { "bookingsCreated", "completed", "cancelledByPatient", "cancelledByClinic", "noShow", "noShowRate", "clinicsWithBookings", "newPatients", "publishedDoctorsNow" },
            Names(totals));
        Assert.Equal(
            new[] { "clinicId", "nameAr", "nameEn", "bookingsCreated", "completed", "cancelledByPatient", "cancelledByClinic", "noShow", "noShowRate" },
            Names(clinic));
        Assert.Equal(new[] { "from", "to", "totals", "clinics" }, Names(response.Body));

        // And nothing in the whole body that could be a patient: no phone, no name, no appointment id.
        var body = response.Body.GetRawText();
        Assert.DoesNotContain(patient.User.Phone, body);
        Assert.DoesNotContain(patient.User.FullName ?? "no-name-on-this-account", body);
    }

    [Fact]
    public async Task The_range_is_cairo_days()
    {
        var admin = await ConsoleAdminAsync();
        var patient = await World.NewPatientAsync();

        // 23:30 on the day before today, Cairo time: the same instant is already the day before in UTC+2, and a UTC day
        // boundary would put it in the wrong day.
        var yesterday = CairoToday.AddDays(-1);
        Assert.True(ClinicTime.TryLocalToUtc(yesterday.ToDateTime(new TimeOnly(23, 30)), Cairo, out var createdAt));
        await SeedAsync(patient.User!.Id, AppointmentStatus.Completed, null, createdAt, 6);

        var yesterdayText = yesterday.ToString("yyyy-MM-dd");
        var todayText = CairoToday.ToString("yyyy-MM-dd");

        var inYesterday = await admin.GetAsync($"{Stats}?from={yesterdayText}&to={yesterdayText}");
        Assert.Equal(1, inYesterday["totals"].GetProperty("completed").GetInt32());

        var inToday = await admin.GetAsync($"{Stats}?from={todayText}&to={todayText}");
        Assert.Equal(0, inToday["totals"].GetProperty("completed").GetInt32());
        Assert.Equal(0, inToday["totals"].GetProperty("bookingsCreated").GetInt32());
    }

    [Fact]
    public async Task An_empty_range_answers_zeros_and_no_rows()
    {
        var admin = await ConsoleAdminAsync();

        var response = await admin.GetAsync($"{Stats}?from=2020-01-01&to=2020-01-31");
        Assert.Equal(200, response.StatusCode);

        var totals = response["totals"];
        Assert.Equal(0, totals.GetProperty("bookingsCreated").GetInt32());
        Assert.Equal(0, totals.GetProperty("completed").GetInt32());
        Assert.Equal(0, totals.GetProperty("noShow").GetInt32());
        Assert.Equal(0m, totals.GetProperty("noShowRate").GetDecimal());
        Assert.Equal(0, totals.GetProperty("clinicsWithBookings").GetInt32());
        Assert.Empty(response["clinics"].EnumerateArray());
        Assert.Equal("2020-01-01", response["from"].GetString());
        Assert.Equal("2020-01-31", response["to"].GetString());
    }

    [Fact]
    public async Task Without_a_range_it_answers_the_last_thirty_cairo_days()
    {
        var admin = await ConsoleAdminAsync();

        var response = await admin.GetAsync(Stats);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal(CairoToday.AddDays(-29).ToString("yyyy-MM-dd"), response["from"].GetString());
        Assert.Equal(CairoToday.ToString("yyyy-MM-dd"), response["to"].GetString());
    }

    [Fact]
    public async Task A_range_that_runs_backwards_is_refused()
    {
        var admin = await ConsoleAdminAsync();

        var response = await admin.GetAsync($"{Stats}?from=2026-02-01&to=2026-01-01");
        Assert.Equal(400, response.StatusCode);
        Assert.Equal("VALIDATION_FAILED", response.Code);
    }

    [Fact]
    public async Task A_range_longer_than_a_year_is_refused_and_names_the_field()
    {
        var admin = await ConsoleAdminAsync();

        var response = await admin.GetAsync($"{Stats}?from=2024-01-01&to=2025-12-31");

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("STATS_RANGE_TOO_LONG", response.Code);
        Assert.Equal("from", response["field"].GetString());

        // A year and a day is still inside the cap, so the boundary itself is allowed.
        var atTheCap = await admin.GetAsync($"{Stats}?from=2025-01-01&to=2026-01-01");
        Assert.Equal(200, atTheCap.StatusCode);
    }

    [Fact]
    public async Task A_clinic_session_is_refused()
    {
        // The clinic's own bearer token is not a console session: the console policy asks for its own scheme.
        var refused = await Staff.GetAsync(Stats);
        Assert.True(refused.StatusCode is 401 or 403, $"a clinic session answered {refused.StatusCode}");
    }

    private static string[] Names(JsonElement element) =>
        element.EnumerateObject().Select(property => property.Name).ToArray();
}
