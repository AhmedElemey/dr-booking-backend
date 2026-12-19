using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Tests;

// Item 12, part 2: the money areas answer to the clinic's own matrix. Today's rules stay the default - the expenses, the
// revenue and a refund are the admin's, reception records what a patient paid and reads the bookings report - and the
// owner can narrow any of them or hand one to a single member.
public class MoneyPermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Expenses = "/api/v1/dashboard/expenses";
    private const string Bookings = "/api/v1/dashboard/reports/bookings";
    private const string Revenue = "/api/v1/dashboard/reports/revenue";

    private Task<Resp> SetRoleAsync(string role, Dictionary<string, bool> permissions) =>
        ClinicAdmin.PutAsync($"/api/v1/dashboard/permissions/roles/{role}", new { permissions });

    private Task<Resp> SetMemberAsync(Guid userId, Dictionary<string, bool?> permissions) =>
        ClinicAdmin.PutAsync($"/api/v1/dashboard/permissions/members/{userId}", new { permissions });

    // A category the clinic can write into: the salaries one is payroll's and refuses a hand-written expense.
    private async Task<Guid> CategoryAsync()
    {
        // A name of its own: the defaults the clinic starts with already include "خامات".
        var created = await ClinicAdmin.PostAsync($"{Expenses}/categories", new { name = $"خامات {Guid.NewGuid():N}"[..12] });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    private int _visits;

    private async Task<Guid> PaidVisitAsync()
    {
        var patient = await World.NewPatientAsync();
        // Each call books a different time: two slots of one doctor may not overlap.
        var slot = await World.NewSlotAsync(Doctor, TimeSpan.FromHours(2 + (2 * _visits++)));
        var service = await World.NewServiceAsync(Doctor);
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = service.Id });
        Assert.Equal(201, booked.StatusCode);
        await ArrivedAsync(booked.Id);
        return booked.Id;
    }

    [Fact]
    public async Task The_defaults_are_the_rules_the_clinic_has_today()
    {
        Enable(FeatureKeys.ClinicFinance, FeatureKeys.Reports);

        Assert.Equal(403, (await Staff.GetAsync(Expenses)).StatusCode);
        Assert.Equal(200, (await ClinicAdmin.GetAsync(Expenses)).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync(Bookings)).StatusCode);
        Assert.Equal(403, (await Staff.GetAsync(Revenue)).StatusCode);
        Assert.Equal(200, (await ClinicAdmin.GetAsync(Revenue)).StatusCode);
    }

    [Fact]
    public async Task The_owner_can_open_the_expenses_for_one_member()
    {
        Enable(FeatureKeys.ClinicFinance, FeatureKeys.CustomPermissions);
        Assert.Equal(403, (await Staff.GetAsync(Expenses)).StatusCode);

        var set = await SetMemberAsync(Staff.User!.Id, new()
        {
            [PermissionKeys.ExpensesView] = true,
            [PermissionKeys.ExpensesEdit] = true,
        });
        Assert.Equal(200, set.StatusCode);

        Assert.Equal(200, (await Staff.GetAsync(Expenses)).StatusCode);
        var created = await Staff.PostAsync(Expenses, new
        {
            categoryId = await CategoryAsync(),
            amountEgp = 450m,
            spentOn = DateOnly.FromDateTime(Now).ToString("yyyy-MM-dd"),
            note = "gauze",
        });
        Assert.Equal(201, created.StatusCode);

        // Nobody else moved: the doctor has no row, and the admin never needs one.
        Assert.Equal(403, (await DoctorSession.GetAsync(Expenses)).StatusCode);
        Assert.Equal(200, (await ClinicAdmin.GetAsync(Expenses)).StatusCode);
    }

    [Fact]
    public async Task The_owner_can_take_recording_a_payment_away_from_reception()
    {
        Enable(FeatureKeys.CustomPermissions);
        var visit = await PaidVisitAsync();
        Assert.Equal(200, (await Staff.PostAsync($"/api/v1/dashboard/appointments/{visit}/mark-paid")).StatusCode);

        var set = await SetRoleAsync("ClinicStaff", new() { [PermissionKeys.PaymentsRecord] = false });
        Assert.Equal(200, set.StatusCode);

        var refused = await Staff.PostAsync($"/api/v1/dashboard/appointments/{visit}/mark-paid");
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal(ErrorCodes.Forbidden, refused.Code);

        // The admin floor is not a role row: a second visit, still unpaid, is recorded by the admin.
        var second = await PaidVisitAsync();
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"/api/v1/dashboard/appointments/{second}/mark-paid")).StatusCode);
    }

    [Fact]
    public async Task The_owner_can_take_the_bookings_report_away_from_reception()
    {
        Enable(FeatureKeys.Reports, FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await Staff.GetAsync(Bookings)).StatusCode);

        Assert.Equal(200, (await SetRoleAsync("ClinicStaff", new() { [PermissionKeys.ReportsBookings] = false })).StatusCode);

        Assert.Equal(403, (await Staff.GetAsync(Bookings)).StatusCode);
        Assert.Equal(200, (await ClinicAdmin.GetAsync(Bookings)).StatusCode);
    }

    [Fact]
    public async Task A_refund_stays_the_admins_until_the_owner_hands_it_over()
    {
        Enable(FeatureKeys.CustomPermissions);
        var visit = await PaidVisitAsync();
        var paid = await ClinicAdmin.PostAsync($"/api/v1/dashboard/appointments/{visit}/mark-paid");
        Assert.Equal(200, paid.StatusCode);

        var payments = await ClinicAdmin.GetAsync("/api/v1/dashboard/payments");
        Assert.Equal(200, payments.StatusCode);
        var paymentId = payments.Body.EnumerateArray().First().GetProperty("id").GetGuid();
        var refund = $"/api/v1/dashboard/payments/{paymentId}/refund";
        Assert.Equal(403, (await Staff.PostAsync(refund, new { reason = "wrong amount" })).StatusCode);

        Assert.Equal(200, (await SetRoleAsync("ClinicStaff", new() { [PermissionKeys.PaymentsRefund] = true })).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync(refund, new { reason = "wrong amount" })).StatusCode);
    }
}
