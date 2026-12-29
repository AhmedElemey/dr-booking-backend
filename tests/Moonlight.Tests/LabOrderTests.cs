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

    [Fact]
    public async Task A_fitted_order_is_the_end_of_the_line()
    {
        Enable(FeatureKeys.LabOrders);
        var (patientUserId, _) = await SeenPatientAsync();
        var id = (await Staff.PostAsync(Route, new { patientUserId, workType = "Crown" })).Id;

        foreach (var step in new[] { "Sent", "Received", "Fitted" })
        {
            Assert.Equal(200, (await Staff.PostAsync($"{Route}/{id}/status", new { status = step })).StatusCode);
        }

        // Every move out of Fitted is refused: the work is in the patient's mouth and the history is written.
        foreach (var target in new[] { "Draft", "Sent", "Received", "Cancelled" })
        {
            var back = await Staff.PostAsync($"{Route}/{id}/status", new { status = target });
            Assert.Equal(409, back.StatusCode);
            Assert.Equal("INVALID_TRANSITION", back.Code);
        }

        Assert.Equal(LabOrderStatus.Fitted, (await World.WithDbAsync(d => d.LabOrders.FindAsync(id).AsTask()))!.Status);
    }

    [Fact]
    public async Task An_order_only_moves_forward()
    {
        Enable(FeatureKeys.LabOrders);
        var (patientUserId, _) = await SeenPatientAsync();
        var id = (await Staff.PostAsync(Route, new { patientUserId, workType = "Bridge" })).Id;

        // Draft cannot skip back (there is nothing behind it), and Sent cannot return to Draft.
        Assert.Equal(200, (await Staff.PostAsync($"{Route}/{id}/status", new { status = "Sent" })).StatusCode);
        var toDraft = await Staff.PostAsync($"{Route}/{id}/status", new { status = "Draft" });
        Assert.Equal(409, toDraft.StatusCode);
        Assert.Equal("INVALID_TRANSITION", toDraft.Code);

        // Received cannot go back to Sent or to Draft.
        Assert.Equal(200, (await Staff.PostAsync($"{Route}/{id}/status", new { status = "Received" })).StatusCode);
        Assert.Equal(409, (await Staff.PostAsync($"{Route}/{id}/status", new { status = "Sent" })).StatusCode);
        Assert.Equal(409, (await Staff.PostAsync($"{Route}/{id}/status", new { status = "Draft" })).StatusCode);

        // A refusal leaves the row where it was, and the forward path still completes.
        Assert.Equal(LabOrderStatus.Received, (await World.WithDbAsync(d => d.LabOrders.FindAsync(id).AsTask()))!.Status);
        var fitted = await Staff.PostAsync($"{Route}/{id}/status", new { status = "Fitted" });
        Assert.Equal(200, fitted.StatusCode);
        Assert.Equal("Fitted", fitted["status"].GetString());
    }

    // A doctor writes a lab order in his own name only, and the clinic admin writes one for any doctor of the clinic (the
    // owner's decision, 29 Dec 2026): a colleague is refused by the role, and the order cannot be moved to him either.
    [Fact]
    public async Task A_doctor_writes_a_lab_order_in_his_own_name_only()
    {
        Enable(FeatureKeys.LabOrders);
        var (patientUserId, _) = await SeenPatientAsync();
        var colleague = await World.NewDoctorAsync(Clinic, "Dr Colleague");

        // His own name: written.
        var mine = await DoctorSession.PostAsync(Route, new { patientUserId, doctorId = Doctor.Id, workType = "Crown" });
        Assert.Equal(201, mine.StatusCode);

        // A colleague of the same clinic: refused by the role.
        var refused = await DoctorSession.PostAsync(Route, new { patientUserId, doctorId = colleague.Id, workType = "Crown" });
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FORBIDDEN", refused.Code);

        // Nor can he move his own order onto the colleague.
        var moved = await DoctorSession.PutAsync($"{Route}/{mine.Id}", new { patientUserId, doctorId = colleague.Id, workType = "Crown" });
        Assert.Equal(403, moved.StatusCode);
        Assert.Equal((Guid?)Doctor.Id, await World.WithDbAsync(d => d.LabOrders.AsNoTracking().Where(o => o.Id == mine.Id).Select(o => o.DoctorId).FirstAsync()));

        // The clinic admin writes one for either doctor.
        Assert.Equal(201, (await ClinicAdmin.PostAsync(Route, new { patientUserId, doctorId = colleague.Id, workType = "Bridge" })).StatusCode);
        Assert.Equal(201, (await ClinicAdmin.PostAsync(Route, new { patientUserId, doctorId = Doctor.Id, workType = "Bridge" })).StatusCode);
    }

    // An order with no doctor named is the doctor's own, on create and on update: the dashboard form has no doctor field
    // for him, and an update must never clear his name (Claude's review of 8a65bab, 29 Dec 2026).
    [Fact]
    public async Task A_doctor_who_names_no_doctor_gets_himself_on_create_and_on_update()
    {
        Enable(FeatureKeys.LabOrders);
        var (patientUserId, _) = await SeenPatientAsync();

        var created = await DoctorSession.PostAsync(Route, new { patientUserId, workType = "Crown" });
        Assert.Equal(201, created.StatusCode);
        Assert.Equal(Doctor.Id, created["doctorId"].GetGuid());

        var updated = await DoctorSession.PutAsync($"{Route}/{created.Id}", new { patientUserId, workType = "Zirconia crown" });
        Assert.Equal(200, updated.StatusCode);
        Assert.Equal(Doctor.Id, updated["doctorId"].GetGuid());
        Assert.Equal((Guid?)Doctor.Id, await World.WithDbAsync(d => d.LabOrders.AsNoTracking().Where(o => o.Id == created.Id).Select(o => o.DoctorId).FirstAsync()));
    }

    // The doctor on an order is a doctor of this clinic (the owner's decision, 29 Dec 2026): another clinic's doctor is a
    // 404 on the way in and on the way out, never an order that carries a stranger's name.
    [Fact]
    public async Task An_order_cannot_name_a_doctor_of_another_clinic()
    {
        Enable(FeatureKeys.LabOrders);
        var (patientUserId, _) = await SeenPatientAsync();
        var otherClinic = await World.NewClinicAsync("Other clinic");
        var stranger = await World.NewDoctorAsync(otherClinic, "Dr Stranger");

        var refused = await Staff.PostAsync(Route, new { patientUserId, doctorId = stranger.Id, workType = "Crown" });
        Assert.Equal(404, refused.StatusCode);
        Assert.Equal("NOT_FOUND", refused.Code);

        // This clinic's own doctor is accepted, and the order cannot then be moved to the stranger.
        var created = await Staff.PostAsync(Route, new { patientUserId, doctorId = Doctor.Id, workType = "Crown" });
        Assert.Equal(201, created.StatusCode);
        var moved = await Staff.PutAsync($"{Route}/{created.Id}", new { patientUserId, doctorId = stranger.Id, workType = "Crown" });
        Assert.Equal(404, moved.StatusCode);
        Assert.Equal("NOT_FOUND", moved.Code);
        Assert.Equal((Guid?)Doctor.Id, await World.WithDbAsync(d => d.LabOrders.AsNoTracking().Where(o => o.Id == created.Id).Select(o => o.DoctorId).FirstAsync()));
    }
}
