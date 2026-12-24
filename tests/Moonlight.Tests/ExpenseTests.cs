using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// What the clinic spent, and the money-out view built on it. An advance counts on the day it was handed over, a payslip
// by its net on the day it was marked paid, and an expense on the day it was spent, without the automatic salaries row
// so nothing is counted twice. Clinic admins only, behind the clinic's own finance switch.
public class ExpenseTests(PostgresFixture db) : AppointmentTestBase(db)
{
    private const string Route = "/api/v1/dashboard/expenses";
    private const string StaffRoute = "/api/v1/dashboard/staff";
    private const string AdvanceRoute = "/api/v1/dashboard/advances";
    private const string PayslipRoute = "/api/v1/dashboard/payslips";

    private void Set(string key, bool on)
    {
        var service = Factory.Services.GetRequiredService<FeatureService>();
        var features = service.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        features[key] = on;
        service.Apply(features, FeatureSources.Console, DateTime.UtcNow);
    }

    private void FinanceOn()
    {
        Set(FeatureKeys.TeamManagement, true);
        Set(FeatureKeys.ClinicFinance, true);
    }

    private DateOnly Today() => ClinicTime.LocalDate(Now, Cairo);

    private async Task<Guid> NewStaffAsync(decimal salary = 3000m)
    {
        var created = await ClinicAdmin.PostAsync(StaffRoute, new
        {
            fullName = "Nour Adel",
            jobTitle = "Assistant",
            monthlySalaryEgp = salary,
            hiredOn = "2026-01-15",
        });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    private async Task<List<System.Text.Json.JsonElement>> CategoriesAsync()
    {
        var categories = await ClinicAdmin.GetAsync($"{Route}/categories");
        Assert.Equal(200, categories.StatusCode);
        return categories.Body.EnumerateArray().ToList();
    }

    private async Task<Guid> CategoryAsync(string name)
    {
        var categories = await CategoriesAsync();
        return categories.First(c => c.GetProperty("name").GetString() == name).GetProperty("id").GetGuid();
    }

    private async Task<Guid> RecordAsync(string category, decimal amount, DateOnly spentOn, string? note = null)
    {
        var created = await ClinicAdmin.PostAsync(Route, new
        {
            categoryId = await CategoryAsync(category),
            amountEgp = amount,
            spentOn = spentOn.ToString("yyyy-MM-dd"),
            note,
        });
        Assert.Equal(201, created.StatusCode);
        return created.Id;
    }

    private async Task<Guid> PaidPayslipAsync(Guid staffId, int year, int month, DateOnly paidOn)
    {
        var draft = await ClinicAdmin.PostAsync(PayslipRoute, new { staffMemberId = staffId, year, month });
        Assert.Equal(201, draft.StatusCode);
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{PayslipRoute}/{draft.Id}/finalize", new { })).StatusCode);
        var paid = await ClinicAdmin.PostAsync($"{PayslipRoute}/{draft.Id}/mark-paid", new
        {
            method = "cash",
            paidOn = paidOn.ToString("yyyy-MM-dd"),
        });
        Assert.Equal(200, paid.StatusCode);
        return draft.Id;
    }

    [Fact]
    public async Task An_expense_is_recorded_listed_and_voided_and_a_voided_row_stops_counting()
    {
        FinanceOn();
        var today = Today();

        // The five the clinic starts with, and the salaries one is the system category.
        var categories = await CategoriesAsync();
        Assert.Equal(5, categories.Count);
        var salaries = Assert.Single(categories.Where(c => c.GetProperty("isSystem").GetBoolean()));
        Assert.Equal("مرتبات", salaries.GetProperty("name").GetString());

        var created = await ClinicAdmin.PostAsync(Route, new
        {
            categoryId = await CategoryAsync("إيجار"),
            amountEgp = 1200m,
            spentOn = today.ToString("yyyy-MM-dd"),
            note = "December rent",
        });
        Assert.Equal(201, created.StatusCode);
        Assert.Equal("Recorded", created.Body.GetProperty("status").GetString());
        Assert.False(created.Body.GetProperty("isAutomatic").GetBoolean());
        Assert.Equal("إيجار", created.Body.GetProperty("categoryName").GetString());
        var expenseId = created.Id;

        var listed = await ClinicAdmin.GetAsync($"{Route}?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, listed.StatusCode);
        Assert.Single(listed.Body.EnumerateArray());

        var moneyOut = await ClinicAdmin.GetAsync($"{Route}/money-out?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, moneyOut.StatusCode);
        Assert.Equal(1200m, moneyOut.Body.GetProperty("expensesEgp").GetDecimal());
        Assert.Equal(1200m, moneyOut.Body.GetProperty("totalEgp").GetDecimal());
        var month = Assert.Single(moneyOut.Body.GetProperty("months").EnumerateArray());
        Assert.Equal(1200m, month.GetProperty("expensesEgp").GetDecimal());
        var byCategory = Assert.Single(moneyOut.Body.GetProperty("expensesByCategory").EnumerateArray());
        Assert.Equal("إيجار", byCategory.GetProperty("name").GetString());

        // Undone with a reason: the row stays, marked voided, and it is no longer money out.
        var voided = await ClinicAdmin.PostAsync($"{Route}/{expenseId}/void", new { reason = "paid twice" });
        Assert.Equal(200, voided.StatusCode);
        Assert.Equal("Voided", voided.Body.GetProperty("status").GetString());
        Assert.Equal("paid twice", voided.Body.GetProperty("voidedReason").GetString());

        var after = await ClinicAdmin.GetAsync($"{Route}/money-out?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(0m, after.Body.GetProperty("expensesEgp").GetDecimal());
        Assert.Equal(0m, after.Body.GetProperty("totalEgp").GetDecimal());

        var again = await ClinicAdmin.PostAsync($"{Route}/{expenseId}/void", new { reason = "again" });
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("INVALID_TRANSITION", again.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Money_out_adds_advances_the_net_of_paid_payslips_and_expenses_without_the_salaries_row()
    {
        FinanceOn();
        var staffId = await NewStaffAsync(salary: 3000m);
        var today = Today();
        var lastMonth = today.AddMonths(-1);
        var lastDay = new DateOnly(lastMonth.Year, lastMonth.Month, DateTime.DaysInMonth(lastMonth.Year, lastMonth.Month));

        // 700 handed over today, which is money out today.
        var advance = await ClinicAdmin.PostAsync(AdvanceRoute, new
        {
            staffMemberId = staffId,
            amountEgp = 700m,
            givenOn = today.ToString("yyyy-MM-dd"),
            reason = "school fees",
        });
        Assert.Equal(201, advance.StatusCode);

        // Last month's salary, marked paid on its last day: 3000 net, and the automatic salaries row is written with it.
        var payslipId = await PaidPayslipAsync(staffId, lastMonth.Year, lastMonth.Month, lastDay);
        await RecordAsync("إيجار", 1200m, today, "December rent");

        var rows = await ClinicAdmin.GetAsync($"{Route}?from={lastDay:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, rows.StatusCode);
        var automatic = Assert.Single(rows.Body.EnumerateArray().Where(x => x.GetProperty("isAutomatic").GetBoolean()));
        Assert.Equal(3000m, automatic.GetProperty("amountEgp").GetDecimal());
        Assert.Equal("مرتبات", automatic.GetProperty("categoryName").GetString());
        Assert.Equal(payslipId, automatic.GetProperty("payslipId").GetGuid());
        Assert.Equal(lastDay.ToString("yyyy-MM-dd"), automatic.GetProperty("spentOn").GetString());

        var moneyOut = await ClinicAdmin.GetAsync($"{Route}/money-out?from={lastDay:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, moneyOut.StatusCode);
        var body = moneyOut.Body;
        Assert.Equal(700m, body.GetProperty("advancesEgp").GetDecimal());
        Assert.Equal(1, body.GetProperty("advanceCount").GetInt32());
        Assert.Equal(3000m, body.GetProperty("payslipsEgp").GetDecimal());
        Assert.Equal(1, body.GetProperty("payslipCount").GetInt32());
        // The automatic salaries row is left out: the payslip's net is already that money.
        Assert.Equal(1200m, body.GetProperty("expensesEgp").GetDecimal());
        Assert.Equal(1, body.GetProperty("expenseCount").GetInt32());
        Assert.Equal(4900m, body.GetProperty("totalEgp").GetDecimal());

        // Month by month: the salary in the month it was paid, the advance and the rent in this one.
        var months = body.GetProperty("months").EnumerateArray().ToList();
        Assert.Equal(2, months.Count);
        Assert.Equal(lastMonth.ToString("yyyy-MM"), months[0].GetProperty("month").GetString());
        Assert.Equal(3000m, months[0].GetProperty("payslipsEgp").GetDecimal());
        Assert.Equal(0m, months[0].GetProperty("expensesEgp").GetDecimal());
        Assert.Equal(today.ToString("yyyy-MM"), months[1].GetProperty("month").GetString());
        Assert.Equal(700m, months[1].GetProperty("advancesEgp").GetDecimal());
        Assert.Equal(1200m, months[1].GetProperty("expensesEgp").GetDecimal());
        Assert.Equal(1900m, months[1].GetProperty("totalEgp").GetDecimal());

        var byCategory = Assert.Single(body.GetProperty("expensesByCategory").EnumerateArray());
        Assert.Equal("إيجار", byCategory.GetProperty("name").GetString());
        Assert.Equal(1200m, byCategory.GetProperty("totalEgp").GetDecimal());
    }

    [Fact]
    public async Task A_hand_written_row_cannot_use_the_salaries_category_and_a_category_name_is_used_once()
    {
        FinanceOn();
        var today = Today();

        var salaries = (await CategoriesAsync()).Single(c => c.GetProperty("isSystem").GetBoolean());
        var refused = await ClinicAdmin.PostAsync(Route, new
        {
            categoryId = salaries.GetProperty("id").GetGuid(),
            amountEgp = 3000m,
            spentOn = today.ToString("yyyy-MM-dd"),
        });
        Assert.Equal(400, refused.StatusCode);
        Assert.Equal("VALIDATION_FAILED", refused.Body.GetProperty("code").GetString());

        var duplicate = await ClinicAdmin.PostAsync($"{Route}/categories", new { name = "إيجار" });
        Assert.Equal(409, duplicate.StatusCode);
        Assert.Equal("EXPENSE_CATEGORY_EXISTS", duplicate.Body.GetProperty("code").GetString());

        // The clinic adds its own, and it is there to record against.
        var added = await ClinicAdmin.PostAsync($"{Route}/categories", new { name = "كهرباء" });
        Assert.Equal(201, added.StatusCode);
        Assert.False(added.Body.GetProperty("isSystem").GetBoolean());
        Assert.Equal(6, (await CategoriesAsync()).Count);
        await RecordAsync("كهرباء", 450m, today, "November bill");
    }

    [Fact]
    public async Task Reopening_a_paid_payslip_voids_the_salaries_expense_it_wrote()
    {
        FinanceOn();
        var staffId = await NewStaffAsync();
        var today = Today();
        var lastMonth = today.AddMonths(-1);
        var firstDay = new DateOnly(lastMonth.Year, lastMonth.Month, 1);

        var payslipId = await PaidPayslipAsync(staffId, lastMonth.Year, lastMonth.Month, today);
        var rows = await ClinicAdmin.GetAsync(Route);
        var automatic = Assert.Single(rows.Body.EnumerateArray().Where(x => x.GetProperty("isAutomatic").GetBoolean()));

        // The row belongs to its payslip: voiding it by hand is refused, reopening the payslip is the way.
        var refused = await ClinicAdmin.PostAsync($"{Route}/{automatic.GetProperty("id").GetGuid()}/void", new { reason = "by hand" });
        Assert.Equal(409, refused.StatusCode);

        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{PayslipRoute}/{payslipId}/reopen", new { reason = "wrong month" })).StatusCode);
        var after = Assert.Single((await ClinicAdmin.GetAsync(Route)).Body.EnumerateArray().Where(x => x.GetProperty("isAutomatic").GetBoolean()));
        Assert.Equal("Voided", after.GetProperty("status").GetString());
        Assert.Equal("wrong month", after.GetProperty("voidedReason").GetString());

        // The month is not paid any more, so it is not money out either.
        var moneyOut = await ClinicAdmin.GetAsync($"{Route}/money-out?from={firstDay:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(0m, moneyOut.Body.GetProperty("payslipsEgp").GetDecimal());
        Assert.Equal(0m, moneyOut.Body.GetProperty("expensesEgp").GetDecimal());
    }

    [Fact]
    public async Task A_money_out_range_is_at_most_two_years()
    {
        FinanceOn();
        var today = Today();

        var tooWide = await ClinicAdmin.GetAsync($"{Route}/money-out?from=2000-01-01&to={today:yyyy-MM-dd}");
        Assert.Equal(400, tooWide.StatusCode);

        var fine = await ClinicAdmin.GetAsync($"{Route}/money-out?from={today.AddMonths(-23):yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(200, fine.StatusCode);
    }

    [Fact]
    public async Task A_receipt_is_uploaded_privately_and_read_back_through_the_route()
    {
        FinanceOn();
        var id = await RecordAsync("إيجار", 250m, Today());

        async Task<HttpResponseMessage> UploadAsync(string name, string type, byte[] bytes)
        {
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            form.Add(file, "file", name);
            return await ClinicAdmin.Client.PutAsync($"{Route}/{id}/receipt", form);
        }

        var pdf = "%PDF-1.4\n%test\n"u8.ToArray();
        Assert.Equal(System.Net.HttpStatusCode.OK, (await UploadAsync("receipt.pdf", "application/pdf", pdf)).StatusCode);

        var row = await ClinicAdmin.GetAsync($"{Route}/{id}");
        Assert.True(row.Body.GetProperty("hasReceipt").GetBoolean());
        Assert.Equal("receipt.pdf", row.Body.GetProperty("receiptFileName").GetString());
        Assert.Equal(pdf.Length, row.Body.GetProperty("receiptBytes").GetInt32());

        // Attaching a money document is written down.
        var attached = Assert.Single(await World.WithDbAsync(d => d.ClinicAuditLog.Where(a => a.EntityId == id && a.Action == "receiptAttached").ToListAsync()));
        Assert.Equal("clinicExpense", attached.Entity);
        Assert.Contains("receipt.pdf", attached.AfterJson);

        // The bucket stays private: the file comes back through the authorized route, with the bearer token.
        var download = await ClinicAdmin.Client.GetAsync($"{Route}/{id}/receipt");
        Assert.Equal(System.Net.HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(pdf, await download.Content.ReadAsByteArrayAsync());

        // A type the clinic cannot hand in is refused, and the receipt it already has stays.
        var refused = await UploadAsync("run.exe", "application/octet-stream", [1, 2, 3]);
        Assert.True((int)refused.StatusCode is 400 or 415 or 422);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await ClinicAdmin.Client.GetAsync($"{Route}/{id}/receipt")).StatusCode);

        // A second upload replaces the first file rather than stacking a second one, and the swap is written down with the
        // key of the file it replaced: nothing is deleted, so the audit is where the old receipt still lives.
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0 };
        Assert.Equal(System.Net.HttpStatusCode.OK, (await UploadAsync("receipt.png", "image/png", png)).StatusCode);
        var replaced = await ClinicAdmin.GetAsync($"{Route}/{id}");
        Assert.Equal("receipt.png", replaced.Body.GetProperty("receiptFileName").GetString());
        Assert.Equal(png.Length, replaced.Body.GetProperty("receiptBytes").GetInt32());
        var swap = Assert.Single(await World.WithDbAsync(d => d.ClinicAuditLog.Where(a => a.EntityId == id && a.Action == "receiptReplaced").ToListAsync()));
        Assert.Contains("receipt.pdf", swap.BeforeJson);
        Assert.Contains("receipt.png", swap.AfterJson);

        // A voided expense keeps the receipt it had: the row is the record, and a receipt is not attached to it after that.
        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Route}/{id}/void", new { reason = "recorded twice" })).StatusCode);
        var afterVoid = await UploadAsync("receipt.jpg", "image/jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0, 0]);
        Assert.Equal(409, (int)afterVoid.StatusCode);
    }

    [Fact]
    public async Task Expenses_are_behind_the_clinics_finance_switch()
    {
        Set(FeatureKeys.TeamManagement, true);
        Set(FeatureKeys.ClinicFinance, false);

        var refused = await ClinicAdmin.GetAsync(Route);
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Body.GetProperty("code").GetString());
    }

    // C5: the cash close stores the day's expenses in numeric(10,2), so one expense above the platform's money cap used
    // to break the close with a 500. A million is still an expense the clinic can record.
    [Fact]
    public async Task An_expense_above_the_money_cap_is_refused_and_the_cap_itself_is_recorded()
    {
        FinanceOn();
        var today = Today();
        var categoryId = await CategoryAsync("إيجار");

        var over = await ClinicAdmin.PostAsync(Route, new { categoryId, amountEgp = 1_000_001m, spentOn = today.ToString("yyyy-MM-dd") });
        Assert.Equal(400, over.StatusCode);

        var atTheCap = await ClinicAdmin.PostAsync(Route, new { categoryId, amountEgp = 1_000_000m, spentOn = today.ToString("yyyy-MM-dd") });
        Assert.Equal(201, atTheCap.StatusCode);
        Assert.Equal(1_000_000m, atTheCap["amountEgp"].GetDecimal());
    }
}
