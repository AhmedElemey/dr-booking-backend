using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 8 of the clinic plan: the work a clinic sends to a dental lab, behind its own switch and off by default.
public class LabOrderTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Route = "/api/v1/dashboard/lab-orders";

    private async Task<(Guid PatientUserId, Guid AppointmentId)> SeenPatientAsync()
    {
        var patient = await World.NewPatientAsync();
        var id = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(3)));
        return (patient.User!.Id, id);
    }

    [Fact]
    public async Task The_switch_is_off_by_default()
    {
        var (patientUserId, _) = await SeenPatientAsync();

        var response = await Staff.PostAsync(Route, new { patientUserId, workType = "Crown" });

        Assert.Equal(403, response.StatusCode);
        Assert.Equal("FEATURE_DISABLED", response.Code);
    }

    [Fact]
    public async Task An_order_is_written_down_and_read_back_with_its_patient_and_doctor()
    {
        Enable(FeatureKeys.LabOrders);
        var (patientUserId, appointmentId) = await SeenPatientAsync();

        var created = await Staff.PostAsync(Route, new
        {
            patientUserId,
            doctorId = Doctor.Id,
            appointmentId,
            tooth = 36,
            workType = "  Zirconia crown  ",
            labName = "El Nour lab",
            dueOn = Today(Now).AddDays(7).ToString("yyyy-MM-dd"),
            costEgp = 1200.5m,
            note = "shade A2",
        });

        Assert.Equal(201, created.StatusCode);
        Assert.Equal("Draft", created["status"].GetString());
        Assert.Equal("Zirconia crown", created["workType"].GetString());
        Assert.Equal(1200.5m, created["costEgp"].GetDecimal());
        Assert.Equal(Doctor.NameAr, created["doctorName"].GetString());

        var list = await Staff.GetAsync(Route);
        Assert.Equal(200, list.StatusCode);
        var row = Assert.Single(list.Body.EnumerateArray());
        Assert.Equal(36, row.GetProperty("tooth").GetInt32());
        Assert.Equal("El Nour lab", row.GetProperty("labName").GetString());
    }

    [Fact]
    public async Task An_order_moves_along_and_a_cancelled_one_stays_cancelled()
    {
        Enable(FeatureKeys.LabOrders);
        var (patientUserId, _) = await SeenPatientAsync();
        var id = (await Staff.PostAsync(Route, new { patientUserId, workType = "Bridge" })).Id;

        var sent = await Staff.PostAsync($"{Route}/{id}/status", new { status = "Sent" });
        Assert.Equal(200, sent.StatusCode);
        Assert.Equal("Sent", sent["status"].GetString());

        var cancelled = await Staff.PostAsync($"{Route}/{id}/status", new { status = "Cancelled" });
        Assert.Equal(200, cancelled.StatusCode);
        var back = await Staff.PostAsync($"{Route}/{id}/status", new { status = "Sent" });
        Assert.Equal(409, back.StatusCode);
        Assert.Equal(LabOrderStatus.Cancelled, (await World.WithDbAsync(d => d.LabOrders.FindAsync(id).AsTask()))!.Status);
    }

    [Fact]
    public async Task An_order_for_a_patient_the_clinic_never_saw_is_refused()
    {
        Enable(FeatureKeys.LabOrders);
        var stranger = await World.NewPatientAsync();

        var response = await Staff.PostAsync(Route, new { patientUserId = stranger.User!.Id, workType = "Crown" });

        Assert.Equal(404, response.StatusCode);
    }

    [Fact]
    public async Task The_orders_cost_lands_in_the_clinics_books_once()
    {
        Enable(FeatureKeys.LabOrders, FeatureKeys.ClinicFinance);
        var (patientUserId, _) = await SeenPatientAsync();
        var id = (await Staff.PostAsync(Route, new { patientUserId, workType = "Zirconia crown", costEgp = 1200m })).Id;

        var recorded = await ClinicAdmin.PostAsync($"{Route}/{id}/expense", new { });

        Assert.Equal(201, recorded.StatusCode);
        var expense = await World.WithDbAsync(d => d.ClinicExpenses.FirstAsync(x => x.LabOrderId == id));
        Assert.Equal(1200m, expense.AmountEgp);
        Assert.Equal(ClinicAdmin.User!.Id, expense.CreatedByUserId);

        // The five categories a clinic starts with are seeded first, and the labs row is the sixth.
        var categories = await World.WithDbAsync(d => d.ClinicExpenseCategories.AsNoTracking()
            .Where(c => c.ClinicId == Clinic.Id).ToListAsync());
        Assert.Equal(6, categories.Count);
        var category = Assert.Single(categories, c => c.Id == expense.CategoryId);
        Assert.Equal("معامل", category.Name);
        // The money is counted once: a second call is refused rather than writing another row.
        Assert.Equal(409, (await ClinicAdmin.PostAsync($"{Route}/{id}/expense", new { })).StatusCode);
        Assert.Equal(1, await World.WithDbAsync(d => d.ClinicExpenses.CountAsync(x => x.LabOrderId == id)));
    }

    [Fact]
    public async Task An_order_with_no_cost_has_nothing_to_record()
    {
        Enable(FeatureKeys.LabOrders, FeatureKeys.ClinicFinance);
        var (patientUserId, _) = await SeenPatientAsync();
        var id = (await Staff.PostAsync(Route, new { patientUserId, workType = "Bridge" })).Id;

        var response = await ClinicAdmin.PostAsync($"{Route}/{id}/expense", new { });

        Assert.Equal(400, response.StatusCode);
    }

    [Fact]
    public async Task Reception_cannot_record_the_orders_cost()
    {
        Enable(FeatureKeys.LabOrders, FeatureKeys.ClinicFinance);
        var (patientUserId, _) = await SeenPatientAsync();
        var id = (await Staff.PostAsync(Route, new { patientUserId, workType = "Bridge", costEgp = 300m })).Id;

        var response = await Staff.PostAsync($"{Route}/{id}/expense", new { });

        Assert.Equal(403, response.StatusCode);
        Assert.False(await World.WithDbAsync(d => d.ClinicExpenses.AnyAsync(x => x.LabOrderId == id)));
    }

    [Fact]
    public async Task A_tooth_number_outside_the_chart_is_refused()
    {
        Enable(FeatureKeys.LabOrders);
        var (patientUserId, _) = await SeenPatientAsync();

        var response = await Staff.PostAsync(Route, new { patientUserId, tooth = 140, workType = "Crown" });

        Assert.Equal(400, response.StatusCode);
    }
}
