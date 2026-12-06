using System.Globalization;

using Moonlight.Api.Domain;

namespace Moonlight.Api.Features.Team;

/// <summary>
/// The printable payslip. One page, Arabic first, with the numbers the clinic recorded: the salary, the bonuses and
/// deductions with their reasons, the advance instalment, the net, and whether it was paid and how. It is opened from the
/// dashboard and printed or saved as a PDF from the browser; nothing here sends it anywhere.
/// </summary>
internal static class PayslipPrint
{
    private static readonly string[] MonthsAr =
    [
        "يناير", "فبراير", "مارس", "أبريل", "مايو", "يونيو",
        "يوليو", "أغسطس", "سبتمبر", "أكتوبر", "نوفمبر", "ديسمبر",
    ];

    public static string Render(PayslipDto payslip, Clinic clinic)
    {
        var month = payslip.PeriodMonth is >= 1 and <= 12 ? MonthsAr[payslip.PeriodMonth - 1] : payslip.PeriodMonth.ToString(CultureInfo.InvariantCulture);
        var status = payslip.Status switch
        {
            "Paid" => "مدفوع",
            "Finalized" => "مثبت",
            _ => "مسودة",
        };
        var paid = payslip.PaidOn is { } paidOn
            ? $"<p class=\"paid\">تم الصرف: {Escape(paidOn.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture))} — {(payslip.PaymentMethod == "Transfer" ? "تحويل" : "نقدي")}</p>"
            : "";

        var rows = new List<string>
        {
            Row("المرتب الأساسي", payslip.BaseSalaryEgp),
        };
        foreach (var line in payslip.Lines)
        {
            var sign = line.Kind == "Bonus" ? "+" : "-";
            rows.Add(Row($"{sign} {(line.Kind == "Bonus" ? "مكافأة" : "خصم")}: {Escape(line.Reason)}", line.AmountEgp));
        }

        if (payslip.AdvanceInstalmentEgp > 0)
        {
            rows.Add(Row("- قسط سلفة", payslip.AdvanceInstalmentEgp));
        }

        return $$"""
            <!doctype html>
            <html lang="ar" dir="rtl">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>كشف مرتب {{Escape(payslip.StaffName)}} — {{month}} {{payslip.PeriodYear}}</title>
            <style>
            body{font-family:system-ui,'Segoe UI',Tahoma,sans-serif;background:#f4f5fb;margin:0;padding:24px;color:#111}
            main{background:#fff;border-radius:16px;padding:32px;max-width:640px;margin:0 auto;box-shadow:0 8px 30px rgba(0,0,0,.08)}
            h1{font-size:22px;margin:0 0 4px}
            .clinic{color:#555;margin:0 0 24px}
            .who{display:flex;justify-content:space-between;gap:16px;border-bottom:1px solid #e5e7eb;padding-bottom:16px;margin-bottom:16px}
            .who div{font-size:15px}
            .who b{display:block;font-size:13px;color:#666;font-weight:600}
            table{width:100%;border-collapse:collapse;margin-bottom:16px}
            td{padding:8px 0;border-bottom:1px solid #f0f1f5;font-size:15px}
            td:last-child{text-align:left;font-variant-numeric:tabular-nums}
            .net td{font-size:18px;font-weight:700;border-bottom:0;padding-top:16px}
            .paid{color:#0e9f9a;font-weight:600}
            .draft{background:#fff7e6;color:#8a5b00;padding:10px 14px;border-radius:10px;font-size:14px}
            .print{font:inherit;font-weight:600;border:0;border-radius:10px;padding:12px 20px;background:#0e9f9a;color:#fff;cursor:pointer;margin-top:16px}
            @media print
            {
            body{background:#fff;padding:0}
            main{box-shadow:none;border-radius:0;max-width:none}
            .print{display:none}
            }
            </style>
            </head>
            <body>
            <main>
            <h1>كشف مرتب</h1>
            <p class="clinic">{{Escape(clinic.NameAr)}} — <span dir="ltr">{{Escape(clinic.Phone)}}</span></p>
            <div class="who">
            <div><b>الاسم</b>{{Escape(payslip.StaffName)}}</div>
            <div><b>الوظيفة</b>{{Escape(payslip.JobTitle)}}</div>
            <div><b>الشهر</b>{{month}} {{payslip.PeriodYear}}</div>
            <div><b>الحالة</b>{{status}}</div>
            </div>
            {{(payslip.Status == "Draft" ? "<p class=\"draft\">مسودة غير مثبتة: الأرقام قابلة للتغيير.</p>" : "")}}
            <table>
            {{string.Join("\n", rows)}}
            <tr class="net"><td>الصافي</td><td>{{Money(payslip.NetEgp)}} جنيه</td></tr>
            </table>
            {{paid}}
            <button class="print" onclick="window.print()">طباعة</button>
            </main>
            </body>
            </html>
            """;
    }

    private static string Row(string label, decimal amount) =>
        $"<tr><td>{label}</td><td>{Money(amount)} جنيه</td></tr>";

    private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Escape(string value) => value
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal)
        .Replace("'", "&#39;", StringComparison.Ordinal);
}
