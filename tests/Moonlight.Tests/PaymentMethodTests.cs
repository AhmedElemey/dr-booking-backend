using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// Item 9 of the clinic plan: the desk writes down how the money came in (cash, InstaPay, wallet) with an optional transfer
// number and who took it, and the clinic admin can correct that record with an audit row.
public class PaymentMethodTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Guid Appointment, Payment Payment)> PaidAsync(object? body = null)
    {
        // Booked with the service, the way the desk does: a visit with no service has no price to collect.
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        var id = booked.Id;
        await ArrivedAsync(id);
        var response = body is null ? await Staff.PostAsync($"{Dash(id)}/mark-paid") : await Staff.PostAsync($"{Dash(id)}/mark-paid", body);
        Assert.Equal(200, response.StatusCode);
        var payment = await World.WithDbAsync(d => d.Payments.AsNoTracking().FirstAsync(p => p.AppointmentId == id));
        return (id, payment);
    }

    [Fact]
    public async Task A_payment_with_no_body_is_still_cash()
    {
        var (_, payment) = await PaidAsync();

        Assert.Equal(PaymentMethod.Cash, payment.Method);
        Assert.Equal("cash", payment.Provider);
        Assert.Null(payment.TransactionRef);
        Assert.Equal(Staff.User!.Id, payment.RecordedByUserId);
    }

    [Fact]
    public async Task InstaPay_is_recorded_with_its_transfer_number_and_who_took_it()
    {
        var (_, payment) = await PaidAsync(new { method = "InstaPay", transactionRef = "  TRX-9912  " });

        Assert.Equal(PaymentMethod.InstaPay, payment.Method);
        Assert.Equal("TRX-9912", payment.TransactionRef);
        Assert.Equal("desk", payment.Provider);
        Assert.Equal(Staff.User!.Id, payment.RecordedByUserId);
    }

    [Fact]
    public async Task The_wallet_is_recorded_without_a_transfer_number()
    {
        var (_, payment) = await PaidAsync(new { method = "Wallet" });

        Assert.Equal(PaymentMethod.Wallet, payment.Method);
        Assert.Null(payment.TransactionRef);
    }

    [Fact]
    public async Task Online_is_not_a_method_the_desk_can_write_down()
    {
        // Booked with the service, the way the desk does: a visit with no service has no price to collect.
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        var id = booked.Id;
        await ArrivedAsync(id);

        var response = await Staff.PostAsync($"{Dash(id)}/mark-paid", new { method = "Online" });

        Assert.Equal(400, response.StatusCode);
        Assert.Empty(await World.WithDbAsync(d => d.Payments.AsNoTracking().Where(p => p.AppointmentId == id).ToListAsync()));
    }

    [Fact]
    public async Task The_clinic_admin_corrects_the_method_and_the_audit_keeps_both_values()
    {
        var (_, payment) = await PaidAsync();

        var fixedUp = await ClinicAdmin.PostAsync($"/api/v1/dashboard/payments/{payment.Id}/method", new { method = "InstaPay", transactionRef = "TRX-1", reason = "the patient transferred" });

        Assert.Equal(200, fixedUp.StatusCode);
        Assert.Equal("InstaPay", fixedUp["method"].GetString());
        Assert.Equal("TRX-1", fixedUp["transactionRef"].GetString());
        var stored = await World.WithDbAsync(d => d.Payments.AsNoTracking().FirstAsync(p => p.Id == payment.Id));
        Assert.Equal(PaymentMethod.InstaPay, stored.Method);
        var audit = Assert.Single(await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking().Where(a => a.EntityId == payment.Id).ToListAsync()));
        Assert.Equal("payment", audit.Entity);
        Assert.Equal("methodChanged", audit.Action);
        Assert.Contains("Cash", audit.BeforeJson);
        Assert.Contains("InstaPay", audit.AfterJson);
        Assert.Equal("the patient transferred", audit.Reason);
    }

    [Fact]
    public async Task Reception_cannot_correct_a_recorded_payment()
    {
        var (_, payment) = await PaidAsync();

        var response = await Staff.PostAsync($"/api/v1/dashboard/payments/{payment.Id}/method", new { method = "Wallet" });

        Assert.Equal(403, response.StatusCode);
        Assert.Equal(PaymentMethod.Cash, (await World.WithDbAsync(d => d.Payments.AsNoTracking().FirstAsync(p => p.Id == payment.Id))).Method);
    }
}
