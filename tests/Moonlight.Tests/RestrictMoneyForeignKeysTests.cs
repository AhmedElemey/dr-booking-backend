using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

using Npgsql;

namespace Moonlight.Tests;

// The money foreign keys are Restrict, so the database itself refuses to delete a row that another row still points at
// (Ahmed, Dec 22, 2026). Until this migration, deleting a slot cascaded its visit away and the visit cascaded its payment,
// which is how a refunded payment left the books. These tests go under the API: they delete the row directly, so what
// refuses them is the constraint and not a 409 from a handler.
public class RestrictMoneyForeignKeysTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task<int> RawAsync(string sql, Guid id) =>
        World.WithDbAsync(d => d.Database.ExecuteSqlRawAsync(sql, id));

    // The Postgres exception is the database answering, not the API: SqlState 23503 is a foreign key violation.
    private static async Task<PostgresException> RefusedAsync(Task<int> work)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => work);
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, ex.SqlState);
        return ex;
    }

    [Fact]
    public async Task The_database_refuses_to_delete_a_slot_that_holds_a_visit_with_a_payment()
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/complete")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/mark-paid")).StatusCode);
        var paymentId = await World.WithDbAsync(d => d.Payments.AsNoTracking()
            .Where(p => p.AppointmentId == booked.Id)
            .Select(p => p.Id)
            .FirstAsync());

        var ex = await RefusedAsync(RawAsync("DELETE FROM slots WHERE id = {0}", slot.Id));

        Assert.Equal("fk_appointments_slots_slot_id", ex.ConstraintName);
        Assert.NotNull(await World.WithDbAsync(d => d.Slots.AsNoTracking().FirstOrDefaultAsync(s => s.Id == slot.Id)));
        Assert.NotNull(await World.WithDbAsync(d => d.Appointments.AsNoTracking().FirstOrDefaultAsync(a => a.Id == booked.Id)));
        Assert.NotNull(await World.WithDbAsync(d => d.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paymentId)));
    }

    [Fact]
    public async Task The_database_refuses_to_delete_a_visit_or_a_payment_that_money_still_points_at()
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        Factory.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/complete")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/mark-paid")).StatusCode);
        var paymentId = await World.WithDbAsync(d => d.Payments.AsNoTracking()
            .Where(p => p.AppointmentId == booked.Id)
            .Select(p => p.Id)
            .FirstAsync());
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"/api/v1/dashboard/payments/{paymentId}/refund", new { reason = "دفعة بالغلط" })).StatusCode);

        // The visit cannot go while its payment row is there.
        var visit = await RefusedAsync(RawAsync("DELETE FROM appointments WHERE id = {0}", booked.Id));
        Assert.Equal("fk_payments_appointments_appointment_id", visit.ConstraintName);

        // The payment cannot go while its refund row is there.
        var payment = await RefusedAsync(RawAsync("DELETE FROM payments WHERE id = {0}", paymentId));
        Assert.Equal("fk_payment_refunds_payments_payment_id", payment.ConstraintName);
    }

    // The seventh key: money a desk payment allocated to an installment is a payment_allocations row, and that row must
    // not go with the installment either (Ahmed, Dec 22, 2026).
    [Fact]
    public async Task The_database_refuses_to_delete_an_installment_that_money_is_allocated_to()
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "تاج", nameEn = "Crown", priceEgp = 3000m });
        Assert.Equal(201, procedure.StatusCode);
        var patient = await World.NewPatientAsync();
        // A day of its own: the other tests here book two hours out and the exclusion constraint is per doctor and hour.
        await World.BookAsync(patient, await LocalSlotAsync(4, 9));
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/treatment-plans", new
        {
            title = "خطة علاج",
            stages = new object[]
            {
                new { title = "المرحلة الأولى", items = new object[] { new { procedureId = procedure.Id, tooth = 36, quantity = 1 } } },
            },
        });
        Assert.Equal(201, plan.StatusCode);
        var split = await DoctorSession.PostAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}/installments/split", new { count = 1, firstDueOn = "2027-01-10" });
        Assert.Equal(200, split.StatusCode);
        var installmentId = split["installments"][0].GetProperty("id").GetGuid();
        Assert.Equal(201, (await ClinicAdmin.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/payments", new { amountEgp = 500m, installmentId, method = "Cash" })).StatusCode);

        var ex = await RefusedAsync(RawAsync("DELETE FROM treatment_plan_installments WHERE id = {0}", installmentId));

        Assert.Equal("fk_payment_allocations_treatment_plan_installments_installment", ex.ConstraintName);
        Assert.NotNull(await World.WithDbAsync(d => d.TreatmentPlanInstallments.AsNoTracking().FirstOrDefaultAsync(i => i.Id == installmentId)));
        Assert.NotNull(await World.WithDbAsync(d => d.PaymentAllocations.AsNoTracking().FirstOrDefaultAsync(a => a.InstallmentId == installmentId)));
    }
}
