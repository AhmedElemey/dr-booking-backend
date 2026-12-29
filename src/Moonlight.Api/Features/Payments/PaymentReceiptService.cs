using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Payments;

/// <summary>One thing a payment was for, in both languages: a visit on a day, or a plan and its installment.</summary>
public sealed record ReceiptLineDto(string Ar, string En);

/// <summary>
/// Everything a patient's receipt shows, from one place, in both languages: the clinic, the patient, the day the money
/// was taken in clinic time, the amount and the way it came in, what it was for, and - when part of it has gone back -
/// the refunded figure and the net paid. The remaining is the patient's balance as the payments screen shows it to the
/// same caller, or null when that screen does not put the patient in front of them at all.
/// </summary>
public sealed record PaymentReceiptDto(
    Guid PaymentId,
    // The payment's own short id: no running number, so a receipt never starts to look like a tax document.
    string ReceiptId,
    // "desk" for a payment the desk recorded, "plan" for money taken against a treatment-plan installment: two tables.
    string Kind,
    string Status,
    string ClinicNameAr,
    string ClinicNameEn,
    string ClinicAddressAr,
    string ClinicAddressEn,
    string ClinicPhone,
    string PatientName,
    DateOnly PaidOn,
    decimal AmountEgp,
    // Cash, InstaPay or wallet at the desk, or Online for a payment the provider took.
    string Method,
    IReadOnlyList<ReceiptLineDto> For,
    // Only when something has been given back: what went back and what the clinic kept.
    decimal? RefundedEgp,
    decimal? NetPaidEgp,
    decimal? RemainingEgp,
    string DisclaimerAr,
    string DisclaimerEn);

/// <summary>
/// Reads what a printed receipt carries. A desk payment and a treatment-plan payment are separate tables, so the id is
/// resolved against both and the receipt says which one it came from; the "for" line names the visit or the plan
/// installment and never the service, the tooth or the diagnosis (F5, Dec 22, 2026). A payment outside the caller's own
/// scope - another clinic's, or another doctor's for a doctor who is not the clinic admin - is not found at all.
/// </summary>
public sealed class PaymentReceiptService(
    MoonlightDbContext db,
    DashboardScope scope,
    PatientBalanceService balances,
    FeatureService features)
{
    public const string DisclaimerAr = "هذا إيصال دفع وليس فاتورة ضريبية.";
    public const string DisclaimerEn = "This is a payment receipt, not a tax invoice.";

    private const string CreditLineAr = "رصيد على حساب المريض";
    private const string CreditLineEn = "credit on the patient's account";

    public async Task<PaymentReceiptDto> GetAsync(Guid paymentId, CancellationToken ct)
    {
        var clinic = await scope.RequireClinicAsync(ct);
        var zone = ClinicTime.FindZone(clinic.Timezone);

        var payment = await scope.Payments().AsNoTracking()
            .Include(p => p.Appointment!).ThenInclude(a => a.Slot)
            .Include(p => p.Appointment!).ThenInclude(a => a.FamilyMember)
            .Include(p => p.Appointment!).ThenInclude(a => a.Patient)
            .FirstOrDefaultAsync(p => p.Id == paymentId, ct);

        // A desk payment and a plan payment are separate tables, so the id is looked for in both before anything else
        // answers: a payment outside the caller's scope is a 404 whatever the paymentReceipts switch says. Read from
        // the attribute the switch answered 403 FEATURE_DISABLED first and told the caller the id exists, which is the
        // one thing a scoped route never does (the owner's finding on the test build, 29 Dec 2026).
        var planPayment = payment is null
            ? await PlanPayments().AsNoTracking()
                .Include(p => p.Installment!).ThenInclude(i => i.Plan)
                .FirstOrDefaultAsync(p => p.Id == paymentId, ct) ?? throw ApiException.NotFound()
            : null;

        // The switch answers for the clinic that owns the row, which is the caller's own clinic once the row is in scope.
        features.Require(FeatureKeys.PaymentReceipts, clinic.Id);

        if (payment is not null)
        {
            // A receipt is a paper that says money was taken, so only money that was: a pending, failed or cancelled
            // payment has none, and neither has a refunded-and-cancelled one (Claude's review, Dec 23, 2026).
            if (payment.Status is not (PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.Refunding))
            {
                throw new ApiException(ErrorCodes.ReceiptNotAvailable);
            }

            return await DeskAsync(payment, clinic, zone, ct);
        }

        // A plan payment is Recorded or Cancelled, and a cancelled one took nothing: the row stays for the history, and
        // it gets no receipt.
        if (planPayment!.Status is not PlanPaymentStatus.Recorded)
        {
            throw new ApiException(ErrorCodes.ReceiptNotAvailable);
        }

        return await PlanAsync(planPayment, clinic, ct);
    }

    // The desk payment: the same rows the payments screen lists, so the receipt can never show a payment that screen hides.
    private async Task<PaymentReceiptDto> DeskAsync(Payment payment, Clinic clinic, TimeZoneInfo zone, CancellationToken ct)
    {
        var allocations = await db.PaymentAllocations.AsNoTracking()
            .Where(a => a.PaymentId == payment.Id)
            .Include(a => a.Appointment!).ThenInclude(a => a.Slot)
            .Include(a => a.Installment!).ThenInclude(i => i.Plan)
            .ToListAsync(ct);

        var lines = new List<ReceiptLineDto>();
        foreach (var allocation in allocations)
        {
            if (allocation.Appointment?.Slot is { } slot)
            {
                AddLine(lines, VisitLine(ClinicTime.LocalDate(slot.StartsAt, zone)));
            }
            else if (allocation.Installment is { } installment && installment.Plan is { } plan)
            {
                AddLine(lines, PlanLine(plan.Title, installment.SortOrder + 1));
            }
        }

        // A payment the desk recorded against a visit before the allocations existed, and a payment taken against the
        // patient with nothing to put it against: the visit when there is one, otherwise the patient's credit.
        if (lines.Count == 0)
        {
            AddLine(lines, payment.Appointment?.Slot is { } own
                ? VisitLine(ClinicTime.LocalDate(own.StartsAt, zone))
                : new ReceiptLineDto(CreditLineAr, CreditLineEn));
        }

        var patientUserId = payment.PatientUserId ?? payment.Appointment?.PatientUserId;
        var patientName = payment.Appointment?.FamilyMember?.FullName
            ?? payment.Appointment?.Patient?.FullName
            ?? await NameOfAsync(patientUserId, null, ct);

        var refunded = payment.RefundedEgp > 0 ? payment.RefundedEgp : (decimal?)null;
        return new PaymentReceiptDto(
            payment.Id,
            ShortId(payment.Id),
            "desk",
            payment.Status.ToString(),
            clinic.NameAr,
            clinic.NameEn,
            clinic.AddressAr,
            clinic.AddressEn,
            clinic.Phone,
            patientName,
            ClinicTime.LocalDate(payment.PaidAt ?? payment.CreatedAt, zone),
            payment.AmountEgp,
            payment.Method.ToString(),
            lines,
            refunded,
            refunded is null ? null : payment.AmountEgp - payment.RefundedEgp,
            await RemainingAsync(patientUserId, ct),
            DisclaimerAr,
            DisclaimerEn);
    }

    // Money taken against a plan installment: the plan and the installment are the whole "for" line.
    private async Task<PaymentReceiptDto> PlanAsync(TreatmentPlanPayment payment, Clinic clinic, CancellationToken ct)
    {
        var plan = payment.Installment?.Plan ?? throw ApiException.NotFound();
        var patientName = await NameOfAsync(plan.PatientUserId, plan.FamilyMemberId, ct);
        return new PaymentReceiptDto(
            payment.Id,
            ShortId(payment.Id),
            "plan",
            payment.Status.ToString(),
            clinic.NameAr,
            clinic.NameEn,
            clinic.AddressAr,
            clinic.AddressEn,
            clinic.Phone,
            patientName,
            payment.PaidOn,
            payment.AmountEgp,
            payment.Method.ToString(),
            [PlanLine(plan.Title, payment.Installment!.SortOrder + 1)],
            // A plan payment is cancelled with a reason, never refunded in part: there is no refunded figure to print.
            null,
            null,
            await RemainingAsync(plan.PatientUserId, ct),
            DisclaimerAr,
            DisclaimerEn);
    }

    // The plan payments the caller may read: his clinic's, and for a doctor who is not the clinic admin only his own plans.
    private IQueryable<TreatmentPlanPayment> PlanPayments()
    {
        var query = db.TreatmentPlanPayments.Where(p => p.ClinicId == scope.ClinicId);
        if (scope.OwnDoctorId is { } doctorId)
        {
            query = query.Where(p => p.Installment!.Plan!.DoctorId == doctorId);
        }

        return query;
    }

    private async Task<decimal?> RemainingAsync(Guid? patientUserId, CancellationToken ct) =>
        patientUserId is { } id ? await balances.RemainingForAsync(id, ct) : null;

    // The person the receipt is for: the family member the visit or the plan was for, otherwise the account holder.
    private async Task<string> NameOfAsync(Guid? patientUserId, Guid? familyMemberId, CancellationToken ct)
    {
        if (familyMemberId is { } member)
        {
            var name = await db.FamilyMembers.AsNoTracking()
                .Where(f => f.Id == member)
                .Select(f => f.FullName)
                .FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        return patientUserId is { } patient
            ? await db.Users.AsNoTracking().Where(u => u.Id == patient).Select(u => u.FullName ?? "").FirstOrDefaultAsync(ct) ?? ""
            : "";
    }

    private static void AddLine(List<ReceiptLineDto> lines, ReceiptLineDto line)
    {
        if (!lines.Any(l => string.Equals(l.En, line.En, StringComparison.Ordinal)))
        {
            lines.Add(line);
        }
    }

    private static ReceiptLineDto VisitLine(DateOnly day) =>
        new($"زيارة يوم {ReadableDate(day, arabic: true)}", $"visit on {ReadableDate(day, arabic: false)}");

    // A receipt is read by a person at the desk, so the day is written the way the rest of the screen writes it, never as
    // an ISO stamp: "29 Dec 2026" and «29 ديسمبر 2026». The month names are held here rather than taken from the machine's
    // culture, because the printed receipt must read the same on every host (F5, 29 Dec 2026).
    private static readonly string[] MonthNamesAr =
    [
        "يناير", "فبراير", "مارس", "أبريل", "مايو", "يونيو",
        "يوليو", "أغسطس", "سبتمبر", "أكتوبر", "نوفمبر", "ديسمبر",
    ];

    private static readonly string[] MonthNamesEn =
    [
        "Jan", "Feb", "Mar", "Apr", "May", "Jun",
        "Jul", "Aug", "Sep", "Oct", "Nov", "Dec",
    ];

    internal static string ReadableDate(DateOnly day, bool arabic)
    {
        var months = arabic ? MonthNamesAr : MonthNamesEn;
        // Latin digits on both lines: the receipt's amounts, its short id and its dates read the same way.
        return $"{day.Day} {months[day.Month - 1]} {day.Year}";
    }

    // The installment as the plan screen numbers it: the stored order is counted from zero, the receipt from one.
    private static ReceiptLineDto PlanLine(string title, int installment) =>
        new($"خطة: {title}، القسط {installment}", $"plan: {title}, installment {installment}");

    // The payment's own short id, the first eight characters of its id, in capitals: short enough to say at the desk and
    // never a running number that could be read as a document number.
    private static string ShortId(Guid id) => id.ToString("N")[..8].ToUpperInvariant();
}
