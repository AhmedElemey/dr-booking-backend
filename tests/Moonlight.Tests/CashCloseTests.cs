using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// F7.1: the day's cash box, counted and closed. The switch is off in the shipped config, so every test turns it on.
public class CashCloseTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Url = "/api/v1/dashboard/finance/cash-close";

    private DateOnly ClinicDay => ClinicTime.LocalDate(Now, Cairo);

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd");

    // A day's money, written straight into the books: cash and InstaPay at the desk, and a cash refund when asked for.
    private Task<(Guid PaymentId, Guid RefundId)> SeedDayAsync(DateOnly day, decimal cash, decimal refund, decimal instaPay) =>
        World.WithDbAsync(async d =>
        {
            var (start, _) = ClinicTime.DayRangeUtc(day, day, Cairo);
            var patientId = await d.Users.Select(u => u.Id).FirstAsync();
            var payment = new Payment
            {
                ClinicId = Clinic.Id,
                PatientUserId = patientId,
                AmountEgp = cash,
                Method = PaymentMethod.Cash,
                Status = PaymentStatus.Paid,
                Provider = "cash",
                PaidAt = start.AddHours(10),
                CreatedAt = start.AddHours(10),
            };
            var insta = new Payment
            {
                ClinicId = Clinic.Id,
                PatientUserId = patientId,
                AmountEgp = instaPay,
                Method = PaymentMethod.InstaPay,
                Status = PaymentStatus.Paid,
                Provider = "instapay",
                PaidAt = start.AddHours(11),
                CreatedAt = start.AddHours(11),
            };
            d.Payments.AddRange(payment, insta);
            PaymentRefund? row = null;
            if (refund > 0)
            {
                row = new PaymentRefund
                {
                    ClinicId = Clinic.Id,
                    PaymentId = payment.Id,
                    Method = PaymentMethod.Cash,
                    AmountEgp = refund,
                    Reason = "test",
                    CreatedAt = start.AddHours(12),
                };
                d.PaymentRefunds.Add(row);
            }

            await d.SaveChangesAsync();
            return (payment.Id, row?.Id ?? Guid.Empty);
        });

    private Task<(Guid PlanId, Guid InstallmentId)> SeedPlanAsync(Guid patientUserId, decimal amount) =>
        World.WithDbAsync(async d =>
        {
            var plan = new TreatmentPlan
            {
                ClinicId = Clinic.Id,
                PatientUserId = patientUserId,
                DoctorId = Doctor.Id,
                Title = "خطة",
                Status = TreatmentPlanStatus.Active,
                CreatedByUserId = ClinicAdmin.User!.Id,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            var installment = new TreatmentPlanInstallment
            {
                ClinicId = Clinic.Id,
                PlanId = plan.Id,
                SortOrder = 0,
                AmountEgp = amount,
                DueOn = DateOnly.FromDateTime(Now),
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            plan.Installments.Add(installment);
            d.TreatmentPlans.Add(plan);
            await d.SaveChangesAsync();
            return (plan.Id, installment.Id);
        });

    // Claude's review of F7.1: a plan payment taken at 23:30 UTC is already the next day in Cairo, and the cash close
    // counts the drawer by the clinic's day. Before this it was dated by the UTC date and landed on the previous day.
    [Fact]
    public async Task A_plan_payment_at_half_past_eleven_utc_counts_on_the_clinic_day()
    {
        // The plan money lives behind its own switch, so the payment route is only open with the installments on.
        Enable(FeatureKeys.CashClose, FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var (_, patient, _) = await CompletedVisitAsync();
        var (planId, installmentId) = await SeedPlanAsync(patient.User!.Id, 300m);

        Factory.Clock.Set(new DateTimeOffset(2026, 12, 22, 23, 30, 0, TimeSpan.Zero));
        var paid = await ClinicAdmin.PostAsync(
            $"/api/v1/dashboard/treatment-plans/{planId}/installments/{installmentId}/payments",
            new { amountEgp = 300m, method = "Cash" });
        Assert.Equal(200, paid.StatusCode);

        var paidOn = await World.WithDbAsync(d => d.TreatmentPlanPayments
            .Where(p => p.InstallmentId == installmentId).Select(p => p.PaidOn).FirstAsync());
        Assert.Equal(new DateOnly(2026, 12, 23), paidOn);

        var clinicDay = await ClinicAdmin.GetAsync($"{Url}?date=2026-12-23");
        Assert.Equal(300m, clinicDay["figures"].GetProperty("planCashEgp").GetDecimal());
        var utcDay = await ClinicAdmin.GetAsync($"{Url}?date=2026-12-22");
        Assert.Equal(0m, utcDay["figures"].GetProperty("planCashEgp").GetDecimal());
    }

    [Fact]
    public async Task The_expected_cash_is_the_reports_cash_column_to_the_piaster()
    {
        Enable(FeatureKeys.CashClose, FeatureKeys.Reports);
        var day = ClinicDay;
        await SeedDayAsync(day, cash: 500m, refund: 100m, instaPay: 200m);

        var figures = await ClinicAdmin.GetAsync($"{Url}?date={Day(day)}");
        Assert.Equal(200, figures.StatusCode);
        var expected = figures["figures"].GetProperty("expectedCashEgp").GetDecimal();
        Assert.Equal(400m, expected);
        Assert.Equal(500m, figures["figures"].GetProperty("cashPaymentsEgp").GetDecimal());
        Assert.Equal(100m, figures["figures"].GetProperty("cashRefundsEgp").GetDecimal());
        Assert.Equal(200m, figures["figures"].GetProperty("instaPayEgp").GetDecimal());

        var report = await ClinicAdmin.GetAsync($"/api/v1/dashboard/reports/revenue?from={Day(day)}&to={Day(day)}");
        Assert.Equal(200, report.StatusCode);
        var totals = report["totals"];
        var reportCash = totals.GetProperty("cashEgp").GetDecimal()
            + totals.GetProperty("planCashEgp").GetDecimal()
            - totals.GetProperty("refundsEgp").GetDecimal();
        Assert.Equal(reportCash, expected);
    }

    [Fact]
    public async Task Closing_stores_the_counted_figure_the_difference_and_who_closed()
    {
        Enable(FeatureKeys.CashClose);
        var day = ClinicDay;
        await SeedDayAsync(day, cash: 500m, refund: 0m, instaPay: 0m);

        var closed = await ClinicAdmin.PostAsync(Url, new { businessDate = Day(day), countedCashEgp = 480m, note = "ناقص ٢٠" });
        Assert.Equal(201, closed.StatusCode);
        Assert.Equal(500m, closed["expectedCashEgp"].GetDecimal());
        Assert.Equal(480m, closed["countedCashEgp"].GetDecimal());
        Assert.Equal(-20m, closed["differenceEgp"].GetDecimal());
        Assert.Equal("ناقص ٢٠", closed["note"].GetString());
        Assert.Equal(ClinicAdmin.User!.Id, closed["closedByUserId"].GetGuid());
        Assert.False(closed["superseded"].GetBoolean());

        var day2 = await ClinicAdmin.GetAsync($"{Url}?date={Day(day)}");
        Assert.Equal(closed.Id, day2["close"].GetProperty("id").GetGuid());
        Assert.Equal(1, day2["history"].GetArrayLength());
    }

    [Fact]
    public async Task A_second_close_of_the_same_day_is_409_even_when_they_run_together()
    {
        Enable(FeatureKeys.CashClose);
        var day = ClinicDay;
        Assert.Equal(201, (await ClinicAdmin.PostAsync(Url, new { businessDate = Day(day), countedCashEgp = 10m })).StatusCode);
        Assert.Equal(409, (await ClinicAdmin.PostAsync(Url, new { businessDate = Day(day), countedCashEgp = 20m })).StatusCode);

        var other = day.AddDays(-1);
        var parallel = await Task.WhenAll(
            ClinicAdmin.PostAsync(Url, new { businessDate = Day(other), countedCashEgp = 1m }),
            ClinicAdmin.PostAsync(Url, new { businessDate = Day(other), countedCashEgp = 2m }));
        Assert.Single(parallel.Where(r => r.StatusCode == 201));
        Assert.Single(parallel.Where(r => r.StatusCode == 409));
    }

    [Fact]
    public async Task A_payment_recorded_after_the_close_shows_as_a_change_and_does_not_move_the_close()
    {
        Enable(FeatureKeys.CashClose);
        var day = ClinicDay;
        var closed = await ClinicAdmin.PostAsync(Url, new { businessDate = Day(day), countedCashEgp = 0m });
        Assert.Equal(201, closed.StatusCode);
        Assert.Equal(0m, closed["expectedCashEgp"].GetDecimal());

        await SeedDayAsync(day, cash: 300m, refund: 0m, instaPay: 0m);

        var day2 = await ClinicAdmin.GetAsync($"{Url}?date={Day(day)}");
        var close = day2["close"];
        Assert.Equal(0m, close.GetProperty("expectedCashEgp").GetDecimal());
        Assert.Equal(300m, close.GetProperty("changedAfterCloseEgp").GetDecimal());
        Assert.Equal(300m, day2["figures"].GetProperty("expectedCashEgp").GetDecimal());
    }

    [Fact]
    public async Task A_reopen_keeps_the_old_row_with_its_reason_and_needs_one()
    {
        Enable(FeatureKeys.CashClose);
        var day = ClinicDay;
        var closed = await ClinicAdmin.PostAsync(Url, new { businessDate = Day(day), countedCashEgp = 100m });
        Assert.Equal(201, closed.StatusCode);

        Assert.Equal(400, (await ClinicAdmin.PostAsync($"{Url}/{closed.Id}/reopen", new { reason = "" })).StatusCode);

        var reopened = await ClinicAdmin.PostAsync($"{Url}/{closed.Id}/reopen", new { reason = "الدرج كان فيه فكة زيادة" });
        Assert.Equal(200, reopened.StatusCode);
        Assert.True(reopened["superseded"].GetBoolean());
        Assert.Equal("الدرج كان فيه فكة زيادة", reopened["reopenReason"].GetString());

        var day2 = await ClinicAdmin.GetAsync($"{Url}?date={Day(day)}");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, day2["close"].ValueKind);
        Assert.Equal(1, day2["history"].GetArrayLength());

        // The day can be closed again now that it was opened.
        Assert.Equal(201, (await ClinicAdmin.PostAsync(Url, new { businessDate = Day(day), countedCashEgp = 120m })).StatusCode);
        Assert.Equal(2, (await ClinicAdmin.GetAsync($"{Url}?date={Day(day)}"))["history"].GetArrayLength());
    }

    [Fact]
    public async Task The_switch_off_is_403_and_a_member_without_the_key_is_403()
    {
        Disable(FeatureKeys.CashClose);
        var off = await ClinicAdmin.GetAsync($"{Url}?date={Day(ClinicDay)}");
        Assert.Equal(403, off.StatusCode);
        Assert.Equal("FEATURE_DISABLED", off.Code);

        Enable(FeatureKeys.CashClose);
        Assert.Equal(403, (await Staff.GetAsync($"{Url}?date={Day(ClinicDay)}")).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync(Url, new { businessDate = Day(ClinicDay), countedCashEgp = 10m })).StatusCode);
        Assert.Equal(403, (await DoctorSession.GetAsync($"{Url}?date={Day(ClinicDay)}")).StatusCode);
    }

    [Fact]
    public async Task The_history_is_this_clinics_own_and_the_money_out_is_an_information_line()
    {
        Enable(FeatureKeys.CashClose);
        var day = ClinicDay;
        await World.WithDbAsync(async d =>
        {
            var category = new ClinicExpenseCategory { ClinicId = Clinic.Id, Name = "مستلزمات", CreatedAt = Now };
            d.ClinicExpenseCategories.Add(category);
            d.ClinicExpenses.Add(new ClinicExpense
            {
                ClinicId = Clinic.Id,
                CategoryId = category.Id,
                AmountEgp = 75m,
                SpentOn = day,
                CreatedByUserId = ClinicAdmin.User!.Id,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });

        var closed = await ClinicAdmin.PostAsync(Url, new { businessDate = Day(day), countedCashEgp = 0m });
        Assert.Equal(201, closed.StatusCode);
        Assert.Equal(75m, closed["moneyOutEgp"].GetDecimal());
        // The money out is information beside the difference: it never moves the expected cash.
        Assert.Equal(0m, closed["expectedCashEgp"].GetDecimal());

        var history = await ClinicAdmin.GetAsync($"{Url}/history");
        Assert.Equal(200, history.StatusCode);
        Assert.Equal(1, history.Body.GetArrayLength());
    }

    // C5: the counted cash column is numeric(10,2), so one count above the platform's money cap used to break the close
    // with a 500. This cap is a whole day's drawer rather than one payment's million, so it is ten million.
    [Fact]
    public async Task A_counted_cash_above_the_money_cap_is_refused_and_the_cap_itself_closes()
    {
        Enable(FeatureKeys.CashClose);
        var day = ClinicDay;
        await SeedDayAsync(day, cash: 500m, refund: 0m, instaPay: 0m);

        var over = await ClinicAdmin.PostAsync(Url, new { businessDate = Day(day), countedCashEgp = 10_000_001m });
        Assert.Equal(400, over.StatusCode);

        var atTheCap = await ClinicAdmin.PostAsync(Url, new { businessDate = Day(day), countedCashEgp = 10_000_000m });
        Assert.Equal(201, atTheCap.StatusCode);
        Assert.Equal(10_000_000m, atTheCap["countedCashEgp"].GetDecimal());
    }
}
