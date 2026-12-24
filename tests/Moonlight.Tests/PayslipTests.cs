using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Payroll: one payslip per person per month. Recorded, never paid from here; the advance instalment is capped so the net
// never goes below zero, and what does not fit stays owed for the next month. Clinic admins only.
public class PayslipTests(PostgresFixture db) : AppointmentTestBase(db)
{
    private const string Route = "/api/v1/dashboard/payslips";
    private const string StaffRoute = "/api/v1/dashboard/staff";
    private const string AdvanceRoute = "/api/v1/dashboard/advances";

    private void Set(string key, bool on)
    {
        var service = Factory.Services.GetRequiredService<FeatureService>();
        var features = service.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        features[key] = on;
        service.Apply(features, FeatureSources.Console, DateTime.UtcNow);
    }

    private static DateOnly ClinicToday(DateTime now) => ClinicTime.LocalDate(now, Cairo);

    private async Task<Guid> NewStaffAsync(string name = "Nour Adel", decimal salary = 3000m)
    {
        var created = await ClinicAdmin.PostAsync(StaffRoute, new
        {
            fullName = name,
            jobTitle = "Assistant",
            monthlySalaryEgp = salary,
            hiredOn = "2026-01-15",
        });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    private async Task<Guid> GiveAsync(Guid staffId, decimal amount, DateOnly? givenOn = null)
    {
        var created = await ClinicAdmin.PostAsync(AdvanceRoute, new
        {
            staffMemberId = staffId,
            amountEgp = amount,
            givenOn = givenOn?.ToString("yyyy-MM-dd"),
            reason = "school fees",
        });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    private async Task<Guid> DraftAsync(Guid staffId, int year, int month)
    {
        var created = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, year, month });
        Assert.Equal(201, created.StatusCode);
        Assert.Equal("Draft", created.Body.GetProperty("status").GetString());
        return created.Id;
    }

    [Fact]
    public async Task The_instalment_is_capped_so_the_net_never_goes_below_zero_and_the_rest_carries_to_the_next_month()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var today = ClinicToday(Now);
        var lastMonth = today.AddMonths(-1);
        // Handed over before the month it is taken from: a payslip never takes from an advance given after that month.
        // Two advances of 2500 rather than one of 5000, because one advance is capped at the salary (Ahmed, Dec 20, 2026)
        // and this test is about a month that owes more than it earns.
        var givenOn = new DateOnly(lastMonth.Year, lastMonth.Month, 1);
        var firstAdvance = await GiveAsync(staffId, 2500m, givenOn);
        // A day apart, so the oldest-first order the instalments follow is fixed rather than a race on the clock.
        var secondAdvance = await GiveAsync(staffId, 2500m, givenOn.AddDays(1));

        // 3000 of salary against 5000 owed: the month carries 3000, the net is zero, and 2000 stays owed.
        var first = await DraftAsync(staffId, lastMonth.Year, lastMonth.Month);
        var finalized = await ClinicAdmin.PostAsync($"{Route}/{first}/finalize", new { });
        Assert.Equal(200, finalized.StatusCode);
        Assert.Equal(3000m, finalized.Body.GetProperty("baseSalaryEgp").GetDecimal());
        Assert.Equal(3000m, finalized.Body.GetProperty("advanceInstalmentEgp").GetDecimal());
        Assert.Equal(0m, finalized.Body.GetProperty("netEgp").GetDecimal());
        Assert.Equal("Finalized", finalized.Body.GetProperty("status").GetString());

        // The oldest advance is paid off first and the rest of the instalment lands on the second one.
        var firstClosed = await ClinicAdmin.GetAsync($"{AdvanceRoute}/{firstAdvance}");
        Assert.Equal("Closed", firstClosed.Body.GetProperty("status").GetString());
        var stillOpen = await ClinicAdmin.GetAsync($"{AdvanceRoute}/{secondAdvance}");
        Assert.Equal("Open", stillOpen.Body.GetProperty("status").GetString());
        Assert.Equal(2000m, stillOpen.Body.GetProperty("outstandingEgp").GetDecimal());

        // The next month takes what is left: 2000 off 3000, and the advance is closed.
        var second = await DraftAsync(staffId, today.Year, today.Month);
        var next = await ClinicAdmin.PostAsync($"{Route}/{second}/finalize", new { });
        Assert.Equal(200, next.StatusCode);
        Assert.Equal(2000m, next.Body.GetProperty("advanceInstalmentEgp").GetDecimal());
        Assert.Equal(1000m, next.Body.GetProperty("netEgp").GetDecimal());

        var closed = await ClinicAdmin.GetAsync($"{AdvanceRoute}/{secondAdvance}");
        Assert.Equal("Closed", closed.Body.GetProperty("status").GetString());
        Assert.Equal(0m, closed.Body.GetProperty("outstandingEgp").GetDecimal());

        // Both instalments point at the payslip they were taken on, never at a new money-out line.
        var repayments = await World.WithDbAsync(d => d.StaffAdvanceRepayments
            .Where(r => (r.StaffAdvanceId == firstAdvance || r.StaffAdvanceId == secondAdvance) && r.CancelledAt == null)
            .OrderBy(r => r.AmountEgp)
            .ToListAsync());
        Assert.Equal(3, repayments.Count);
        Assert.All(repayments, r => Assert.NotNull(r.PayslipId));
        Assert.Equal(new[] { 500m, 2000m, 2500m }, repayments.Select(r => r.AmountEgp).ToArray());
    }

    [Fact]
    public async Task An_advance_given_after_the_month_is_not_taken_from_that_month()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var today = ClinicToday(Now);
        var lastMonth = today.AddMonths(-1);
        var payslipId = await DraftAsync(staffId, lastMonth.Year, lastMonth.Month);

        // Handed over this month: last month's payslip has no business taking from it.
        await GiveAsync(staffId, 1000m, today);

        var finalized = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { });
        Assert.Equal(200, finalized.StatusCode);
        Assert.Equal(0m, finalized.Body.GetProperty("advanceInstalmentEgp").GetDecimal());
        Assert.Equal(3000m, finalized.Body.GetProperty("netEgp").GetDecimal());
    }

    [Fact]
    public async Task Deductions_cannot_push_the_net_below_zero_and_a_bonus_is_part_of_the_month()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var today = ClinicToday(Now);
        var payslipId = await DraftAsync(staffId, today.Year, today.Month);

        var deduction = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/lines", new { kind = "Deduction", amountEgp = 3500m, reason = "absent three days" });
        Assert.Equal(201, deduction.StatusCode);

        var refused = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { });
        Assert.Equal(400, refused.StatusCode);
        Assert.Equal("VALIDATION_FAILED", refused.Code);

        var bonus = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/lines", new { kind = "Bonus", amountEgp = 1000m, reason = "extra shifts" });
        Assert.Equal(201, bonus.StatusCode);

        // 3000 + 1000 - 3500 = 500: the salaries figure is the month before any advance.
        var finalized = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { });
        Assert.Equal(200, finalized.StatusCode);
        Assert.Equal(1000m, finalized.Body.GetProperty("bonusEgp").GetDecimal());
        Assert.Equal(3500m, finalized.Body.GetProperty("deductionEgp").GetDecimal());
        Assert.Equal(500m, finalized.Body.GetProperty("netEgp").GetDecimal());
        Assert.Equal(2, finalized.Body.GetProperty("lines").GetArrayLength());

        // A line on a finalized payslip is refused: reopen it first.
        var late = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/lines", new { kind = "Bonus", amountEgp = 10m, reason = "late" });
        Assert.Equal(409, late.StatusCode);
        Assert.Equal("PAYSLIP_NOT_DRAFT", late.Code);
    }

    [Fact]
    public async Task A_finalized_payslip_reopens_with_a_reason_and_the_advance_owes_it_again()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var advanceId = await GiveAsync(staffId, 1000m);
        var today = ClinicToday(Now);
        var payslipId = await DraftAsync(staffId, today.Year, today.Month);

        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { })).StatusCode);
        Assert.Equal("Closed", (await ClinicAdmin.GetAsync($"{AdvanceRoute}/{advanceId}")).Body.GetProperty("status").GetString());

        var noReason = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/reopen", new { });
        Assert.Equal(400, noReason.StatusCode);

        var reopened = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/reopen", new { reason = "the bonus was wrong" });
        Assert.Equal(200, reopened.StatusCode);
        Assert.Equal("Draft", reopened.Body.GetProperty("status").GetString());
        Assert.Equal(0m, reopened.Body.GetProperty("netEgp").GetDecimal());
        Assert.Equal("the bonus was wrong", reopened.Body.GetProperty("reopenedReason").GetString());

        // The instalment stopped counting: the advance owes the whole amount again and is open.
        var advance = await ClinicAdmin.GetAsync($"{AdvanceRoute}/{advanceId}");
        Assert.Equal("Open", advance.Body.GetProperty("status").GetString());
        Assert.Equal(1000m, advance.Body.GetProperty("outstandingEgp").GetDecimal());

        // The cancelled row stays, with the reason: the trail is kept.
        var cancelled = await World.WithDbAsync(d => d.StaffAdvanceRepayments
            .Where(r => r.StaffAdvanceId == advanceId && r.CancelledAt != null)
            .ToListAsync());
        Assert.Equal("the bonus was wrong", Assert.Single(cancelled).CancelledReason);

        var audit = await World.WithDbAsync(d => d.ClinicAuditLog
            .Where(a => a.Entity == "payslip" && a.EntityId == payslipId && a.Action == "reopened")
            .ToListAsync());
        Assert.Equal("the bonus was wrong", Assert.Single(audit).Reason);

        // Finalizing again takes the instalment once, not twice.
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { })).StatusCode);
        var live = await World.WithDbAsync(d => d.StaffAdvanceRepayments
            .Where(r => r.StaffAdvanceId == advanceId && r.CancelledAt == null)
            .ToListAsync());
        Assert.Equal(1000m, Assert.Single(live).AmountEgp);
    }

    [Fact]
    public async Task Mark_paid_records_the_day_and_the_way_and_needs_a_finalized_payslip()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 4000m);
        var today = ClinicToday(Now);
        var payslipId = await DraftAsync(staffId, today.Year, today.Month);

        var early = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/mark-paid", new { method = "cash" });
        Assert.Equal(409, early.StatusCode);
        Assert.Equal("PAYSLIP_NOT_FINALIZED", early.Code);

        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { })).StatusCode);

        var badMethod = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/mark-paid", new { method = "cheque" });
        Assert.Equal(400, badMethod.StatusCode);

        var paid = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/mark-paid", new { paidOn = today.ToString("yyyy-MM-dd"), method = "transfer" });
        Assert.Equal(200, paid.StatusCode);
        Assert.Equal("Paid", paid.Body.GetProperty("status").GetString());
        Assert.Equal("Transfer", paid.Body.GetProperty("paymentMethod").GetString());
        Assert.Equal(today.ToString("yyyy-MM-dd"), paid.Body.GetProperty("paidOn").GetString());

        // Reopening a paid payslip clears the day and the way: the money is not recorded as gone.
        var reopened = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/reopen", new { reason = "paid twice" });
        Assert.Equal(200, reopened.StatusCode);
        Assert.Equal("Draft", reopened.Body.GetProperty("status").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, reopened.Body.GetProperty("paidOn").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, reopened.Body.GetProperty("paymentMethod").ValueKind);
    }

    [Fact]
    public async Task One_payslip_per_person_per_month_and_no_month_after_this_one()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync();
        var today = ClinicToday(Now);
        await DraftAsync(staffId, today.Year, today.Month);

        var twice = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, year = today.Year, month = today.Month });
        Assert.Equal(409, twice.StatusCode);
        Assert.Equal("PAYSLIP_EXISTS", twice.Code);

        var next = today.AddMonths(1);
        var future = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, year = next.Year, month = next.Month });
        Assert.Equal(400, future.StatusCode);
        Assert.Equal("VALIDATION_FAILED", future.Code);

        var badMonth = await ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, year = today.Year, month = 13 });
        Assert.Equal(400, badMonth.StatusCode);

        var noOne = await ClinicAdmin.PostAsync(Route, new { year = today.Year, month = today.Month });
        Assert.Equal(400, noOne.StatusCode);

        // A staff member of another clinic is not found, never forbidden.
        var stranger = await ClinicAdmin.PostAsync(Route, new { staffMemberId = Guid.NewGuid(), year = today.Year, month = today.Month });
        Assert.Equal(404, stranger.StatusCode);
    }

    [Fact]
    public async Task The_suggestion_reports_the_month_and_never_adds_a_deduction_by_itself()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var today = ClinicToday(Now);

        var suggestion = await ClinicAdmin.GetAsync($"{Route}/suggestion?staffMemberId={staffId}&year={today.Year}&month={today.Month}");
        Assert.Equal(200, suggestion.StatusCode);
        Assert.Equal("Nour Adel", suggestion.Body.GetProperty("staffName").GetString());
        Assert.Equal(3000m, suggestion.Body.GetProperty("baseSalaryEgp").GetDecimal());
        Assert.True(suggestion.Body.GetProperty("absentDays").GetInt32() >= 0);
        Assert.Contains("suggestion only", suggestion.Body.GetProperty("note").GetString());
        // The dashboard words the hint itself, so the API sends a code; a person with no schedule has nothing to report.
        Assert.Equal(0, suggestion.Body.GetProperty("scheduledDays").GetInt32());
        Assert.Equal("noSchedule", suggestion.Body.GetProperty("noteCode").GetString());

        // Reading the suggestion writes nothing: the month still has no payslip and the staff record is untouched.
        var list = await ClinicAdmin.GetAsync($"{Route}?staffMemberId={staffId}");
        Assert.Equal(200, list.StatusCode);
        Assert.Empty(list.Body.EnumerateArray());
    }

    [Fact]
    public async Task The_suggestion_codes_a_month_the_person_was_scheduled_for()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var today = ClinicToday(Now);
        var first = new DateOnly(today.Year, today.Month, 1);

        // A week of work days, starting before the month, so the month's figures come from a real schedule.
        var schedule = await ClinicAdmin.PutAsync(
            $"/api/v1/dashboard/attendance/schedule/{staffId}",
            new { startsAt = "09:00", endsAt = "17:00", graceMinutes = 10, workDaysMask = 127, effectiveFrom = first.ToString("yyyy-MM-dd") });
        Assert.Equal(200, schedule.StatusCode);

        var suggestion = await ClinicAdmin.GetAsync($"{Route}/suggestion?staffMemberId={staffId}&year={today.Year}&month={today.Month}");
        Assert.Equal(200, suggestion.StatusCode);
        Assert.True(suggestion.Body.GetProperty("scheduledDays").GetInt32() > 0);
        Assert.Equal("attendance", suggestion.Body.GetProperty("noteCode").GetString());
        // The sentence stays for a client that does not know the code.
        Assert.Contains("suggestion only", suggestion.Body.GetProperty("note").GetString());
    }

    [Fact]
    public async Task The_print_page_shows_the_month_the_instalment_and_the_net()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        await GiveAsync(staffId, 500m);
        var today = ClinicToday(Now);
        var payslipId = await DraftAsync(staffId, today.Year, today.Month);
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { })).StatusCode);

        using var response = await ClinicAdmin.Client.GetAsync($"{Route}/{payslipId}/print");
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("كشف مرتب", html);
        Assert.Contains("Nour Adel", html);
        Assert.Contains("2500.00", html);
        // A bare +2022… on an Arabic page printed as 2022…+: the number is its own left-to-right run.
        Assert.Contains($"<span dir=\"ltr\">{Clinic.Phone}</span>", html);
    }

    [Fact]
    public async Task The_admin_can_take_less_than_the_month_can_carry_and_never_more_than_is_owed()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var advanceId = await GiveAsync(staffId, 3000m);
        var today = ClinicToday(Now);
        var payslipId = await DraftAsync(staffId, today.Year, today.Month);

        var tooMuch = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { advanceInstalmentEgp = 4000m });
        Assert.Equal(400, tooMuch.StatusCode);
        Assert.Equal("VALIDATION_FAILED", tooMuch.Code);

        var moreThanTheNet = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { advanceInstalmentEgp = 3500m });
        Assert.Equal(400, moreThanTheNet.StatusCode);

        // The admin says 500 this month: the net is 2500 and the advance still owes 2500.
        var finalized = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { advanceInstalmentEgp = 500m });
        Assert.Equal(200, finalized.StatusCode);
        Assert.Equal(500m, finalized.Body.GetProperty("advanceInstalmentEgp").GetDecimal());
        Assert.Equal(2500m, finalized.Body.GetProperty("netEgp").GetDecimal());
        Assert.Equal(2500m, (await ClinicAdmin.GetAsync($"{AdvanceRoute}/{advanceId}")).Body.GetProperty("outstandingEgp").GetDecimal());
    }

    [Fact]
    public async Task A_line_is_cancelled_with_a_reason_and_the_month_ignores_it()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var today = ClinicToday(Now);
        var payslipId = await DraftAsync(staffId, today.Year, today.Month);

        var added = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/lines", new { kind = "Deduction", amountEgp = 500m, reason = "absent two days" });
        Assert.Equal(201, added.StatusCode);
        var lineId = added.Body.GetProperty("lines")[0].GetProperty("id").GetGuid();

        var noReason = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/lines/{lineId}/cancel", new { });
        Assert.Equal(400, noReason.StatusCode);

        var cancelled = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/lines/{lineId}/cancel", new { reason = "she was on holiday" });
        Assert.Equal(200, cancelled.StatusCode);
        var line = cancelled.Body.GetProperty("lines")[0];
        Assert.Equal("she was on holiday", line.GetProperty("cancelledReason").GetString());
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, line.GetProperty("cancelledAt").ValueKind);

        // The row stays and the month's sums ignore it: the net is the whole salary.
        var finalized = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { });
        Assert.Equal(200, finalized.StatusCode);
        Assert.Equal(0m, finalized.Body.GetProperty("deductionEgp").GetDecimal());
        Assert.Equal(3000m, finalized.Body.GetProperty("netEgp").GetDecimal());

        var rows = await World.WithDbAsync(d => d.PayslipLines.Where(l => l.PayslipId == payslipId).ToListAsync());
        Assert.Single(rows);
    }

    [Fact]
    public async Task Two_finalizes_at_once_take_the_advance_once()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var advanceId = await GiveAsync(staffId, 2000m);
        var today = ClinicToday(Now);
        var payslipId = await DraftAsync(staffId, today.Year, today.Month);

        var results = await Task.WhenAll(
            ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { }),
            ClinicAdmin.PostAsync($"{Route}/{payslipId}/finalize", new { }));

        Assert.Single(results, r => r.StatusCode == 200);
        Assert.All(results.Where(r => r.StatusCode != 200), r => Assert.Equal(409, r.StatusCode));

        var live = await World.WithDbAsync(d => d.StaffAdvanceRepayments
            .Where(r => r.StaffAdvanceId == advanceId && r.CancelledAt == null)
            .ToListAsync());
        Assert.Equal(2000m, live.Sum(r => r.AmountEgp));
    }

    [Fact]
    public async Task Opening_the_same_month_at_once_makes_one_payslip_and_answers_the_rest_409()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var today = ClinicToday(Now);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            ClinicAdmin.PostAsync(Route, new { staffMemberId = staffId, year = today.Year, month = today.Month })));

        Assert.Single(results, r => r.StatusCode == 201);
        Assert.All(results.Where(r => r.StatusCode != 201), r =>
        {
            Assert.Equal(409, r.StatusCode);
            Assert.Equal("PAYSLIP_EXISTS", r.Code);
        });
        var rows = await World.WithDbAsync(d => d.Payslips
            .Where(p => p.StaffMemberId == staffId && p.PeriodYear == today.Year && p.PeriodMonth == today.Month)
            .ToListAsync());
        Assert.Single(rows);
    }

    [Fact]
    public async Task The_switch_off_and_every_role_below_a_clinic_admin_are_refused()
    {
        Set(FeatureKeys.TeamManagement, false);
        var off = await ClinicAdmin.GetAsync(Route);
        Assert.Equal(403, off.StatusCode);
        Assert.Equal("FEATURE_DISABLED", off.Code);

        Set(FeatureKeys.TeamManagement, true);
        var reception = await World.LoginAsync(await World.NewStaffAsync(Clinic, isAdmin: false));
        Assert.Equal(403, (await reception.GetAsync(Route)).StatusCode);
        Assert.Equal(403, (await reception.PostAsync(Route, new { staffMemberId = Guid.NewGuid() })).StatusCode);

        var doctor = await World.NewDoctorAsync(Clinic, "Doc A");
        var doctorSession = await World.LoginAsync(await World.WithDbAsync(d => d.Users.FirstAsync(u => u.Id == doctor.UserId)));
        Assert.Equal(403, (await doctorSession.GetAsync(Route)).StatusCode);
    }

    // A paid payslip is money out in the cash close, so a line on it carries the same one-million cap.
    [Fact]
    public async Task A_payslip_line_above_the_money_cap_is_refused_and_the_cap_itself_is_accepted()
    {
        Set(FeatureKeys.TeamManagement, true);
        var staffId = await NewStaffAsync(salary: 3000m);
        var today = ClinicToday(Now);
        var payslipId = await DraftAsync(staffId, today.Year, today.Month);

        var over = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/lines", new { kind = "Bonus", amountEgp = 1_000_001m, reason = "extra shifts" });
        Assert.Equal(400, over.StatusCode);
        Assert.Equal("VALIDATION_FAILED", over.Code);

        var atCap = await ClinicAdmin.PostAsync($"{Route}/{payslipId}/lines", new { kind = "Bonus", amountEgp = 1_000_000m, reason = "extra shifts" });
        Assert.Equal(201, atCap.StatusCode);
    }
}
