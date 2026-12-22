using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Family;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Insurance;
using Moonlight.Api.Features.Me;
using Moonlight.Api.Features.Payments;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Features.Reviews;

namespace Moonlight.Api.Features.Appointments;

public sealed class AppointmentMapper(Language lang, FeatureService features, ClinicConfig config)
{
    /// <summary>The language this request reads in, so a projection can pick its column in SQL.</summary>
    public bool English => lang.IsEnglish;

    public static IQueryable<Appointment> WithDetails(IQueryable<Appointment> query) =>
        query.Include(a => a.Slot!).ThenInclude(s => s.Doctor!).ThenInclude(d => d.Clinic)
            .Include(a => a.Service)
            .Include(a => a.Patient)
            .Include(a => a.FamilyMember)
            .Include(a => a.InsuranceProvider)
            .Include(a => a.Review)
            .Include(a => a.Payments)
            .Include(a => a.Allocations).ThenInclude(x => x.Payment);

    /// <summary>
    /// One agenda row, read as columns: the list needs these values and nothing else, so it does not pull every column
    /// of the visit, its slot, its doctor, its clinic, its patient, its payments and its allocations (Ahmed, Dec 20,
    /// 2026: fewer columns, and a plan an index can carry).
    /// </summary>
    public static IQueryable<DashboardListRow> ToDashboardRows(IQueryable<Appointment> query, bool english) =>
        query.Select(a => new DashboardListRow(
            a.Id,
            a.Status,
            a.SlotId,
            a.Slot!.StartsAt,
            a.Slot.EndsAt,
            a.Slot.Doctor!.Clinic!.Timezone,
            a.Slot.DoctorId,
            english ? a.Slot.Doctor.NameEn : a.Slot.Doctor.NameAr,
            a.PatientUserId,
            a.Patient!.FullName,
            a.Patient.Phone,
            a.Patient.IsActive,
            a.ServiceId,
            a.Service == null ? null : english ? a.Service.NameEn : a.Service.NameAr,
            a.Service == null ? (int?)null : a.Service.DurationMinutes,
            a.Service == null ? (decimal?)null : a.Service.PriceEgp,
            a.PatientNote,
            a.CancelledBy,
            a.CancelReason,
            a.Mode,
            a.PriceEgp,
            a.DiscountEgp,
            a.Slot.Doctor.ConsultationFeeEgp,
            a.FamilyMemberId,
            a.FamilyMember == null ? null : a.FamilyMember.FullName,
            a.FamilyMember == null ? (FamilyRelation?)null : a.FamilyMember.Relation,
            a.InsuranceProviderId,
            a.InsuranceProvider == null ? null : english ? a.InsuranceProvider.NameEn : a.InsuranceProvider.NameAr,
            a.InsuranceMemberNumber,
            a.InsuranceStatus,
            a.InsuranceNote,
            a.Review == null ? (int?)null : a.Review.Rating,
            a.Review == null ? null : a.Review.Comment,
            a.CheckedInAt,
            a.StartedAt,
            a.NoShowReason,
            a.NoShowNote,
            a.Patient!.PreferredLanguage,
            a.FollowUpDays,
            a.FollowUpOn));

    /// <summary>The agenda's row of an appointment, mapped to the same shape the detail and the other lists return.</summary>
    public DashboardAppointmentDto ToDashboardDto(DashboardListRow a, AppointmentPayments payments, bool patientPhoneVisible, bool blocked = false)
    {
        var (local, zone) = Local(a.StartsAt, a.Timezone);
        var price = PriceOf(a);
        var anonymous = !a.PatientActive && a.PatientPhone.StartsWith('~');
        return new DashboardAppointmentDto(
            a.Id,
            a.Status,
            a.SlotId,
            a.StartsAt,
            a.EndsAt,
            local,
            zone,
            new DashboardDoctorRefDto(a.DoctorId, a.DoctorName),
            anonymous
                ? new PatientRefDto(a.PatientId, lang.Pick("مريض مجهول", "Anonymous patient"), "")
                : new PatientRefDto(a.PatientId, a.PatientName, PatientPhoneField.For(a.PatientPhone, a.PatientActive, patientPhoneVisible)),
            a.ServiceId is { } serviceId && a.ServiceName is { } serviceName
                ? new ServiceRefDto(serviceId, serviceName, a.ServiceMinutes ?? 0, a.ServicePrice)
                : null,
            a.PatientNote,
            a.CancelledBy,
            a.CancelReason,
            a.Mode,
            price,
            a.DiscountEgp,
            Math.Max(0, price - a.DiscountEgp),
            PaymentStatusOf(price, a.DiscountEgp, payments),
            // Deposits are off platform-wide today (DepositPolicy answers 0 for every clinic), so the agenda's row asks
            // the same policy the detail does rather than carrying the clinic's columns for it.
            DepositPolicy.AmountFor(null, config) is var required and > 0 ? Math.Min(required, Math.Max(0, price - a.DiscountEgp)) : 0m,
            payments.DepositPaid,
            a.FamilyMemberId is { } familyId && a.FamilyName is { } familyName && a.FamilyRelation is { } relation
                ? new FamilyMemberRefDto(familyId, familyName, relation)
                : null,
            a.InsuranceProviderId is { } providerId && a.InsuranceName is { } providerName
                ? new InsuranceRefDto(new InsuranceProviderRefDto(providerId, providerName), a.InsuranceMemberNumber, a.InsuranceStatus ?? InsuranceStatus.Pending, a.InsuranceNote)
                : null,
            a.ReviewRating is { } rating ? new ReviewRefDto(rating, a.ReviewComment) : null,
            a.CheckedInAt,
            a.StartedAt,
            a.NoShowReason,
            a.NoShowNote,
            // The badge only while the clinic's block switch is on: with it off nothing is blocked and no row is marked.
            blocked && features.IsEnabled(FeatureKeys.PatientBlock),
            a.PatientLanguage,
            a.FollowUpDays,
            a.FollowUpOn);
    }

    // The price the visit carries: the snapshot taken at booking, else today's service price, else the doctor's fee.
    private static decimal PriceOf(DashboardListRow a) => a.PriceEgp ?? a.ServicePrice ?? a.DoctorFee ?? 0m;

    // The same answer PaymentStatusOf gives from a loaded visit, worked out from the row's payment figures.
    private static AppointmentPaymentStatus PaymentStatusOf(decimal price, decimal discount, AppointmentPayments payments)
    {
        if (payments.LiveCount > 0)
        {
            return payments.LiveDeposits == payments.LiveCount ? AppointmentPaymentStatus.DepositPaid : AppointmentPaymentStatus.Paid;
        }

        if (payments.AllocatedPaid > 0 && payments.AllocatedPaid >= Math.Max(0, price - discount))
        {
            return AppointmentPaymentStatus.Paid;
        }

        if (payments.HasPending)
        {
            return AppointmentPaymentStatus.Pending;
        }

        return payments.HasRefunded ? AppointmentPaymentStatus.Refunded : AppointmentPaymentStatus.Unpaid;
    }

    public AppointmentDto ToPatientDto(Appointment a, int? queuePosition = null)
    {
        var slot = a.Slot!;
        var doctor = slot.Doctor!;
        var clinic = doctor.Clinic!;
        var (local, zone) = Local(slot.StartsAt, clinic.Timezone);
        var price = PriceOf(a);
        // A price the patient may not read is not a price: with the doctor's prices hidden the amount fields answer null,
        // the way his card and the coupon check already do. It does not depend on the visit's status or on whether it was
        // paid, and the clinic's own view keeps the real numbers.
        var pricesVisible = doctor.ShowPrices && clinic.ShowPrices && features.IsEnabled(FeatureKeys.PublicPrices, slot.ClinicId);
        return new AppointmentDto(
            a.Id,
            a.Status,
            a.SlotId,
            slot.StartsAt,
            slot.EndsAt,
            local,
            zone,
            new DoctorRefDto(doctor.Id, doctor.Slug, lang.Pick(doctor.NameAr, doctor.NameEn), doctor.PhotoUrl),
            new ClinicRefDto(clinic.Id, lang.Pick(clinic.NameAr, clinic.NameEn), lang.Pick(clinic.AddressAr, clinic.AddressEn), clinic.Phone, clinic.Latitude, clinic.Longitude),
            ToService(a.Service, pricesVisible),
            a.PatientNote,
            a.CancelledBy,
            a.CancelReason,
            a.Mode,
            pricesVisible ? price : null,
            pricesVisible ? a.DiscountEgp : null,
            pricesVisible ? Math.Max(0, price - a.DiscountEgp) : null,
            PaymentStatusOf(a),
            DepositRequiredOf(a, price),
            DepositPaidOf(a),
            ToFamily(a.FamilyMember),
            ToInsurance(a),
            features.IsEnabled(FeatureKeys.Reviews, slot.ClinicId) && a.Status == AppointmentStatus.Completed && a.Review is null,
            ToReview(a.Review),
            queuePosition,
            a.FollowUpDays,
            a.FollowUpOn);
    }

    public DashboardAppointmentDto ToDashboardDto(Appointment a, bool patientPhoneVisible)
    {
        var slot = a.Slot!;
        var doctor = slot.Doctor!;
        var (local, zone) = Local(slot.StartsAt, doctor.Clinic!.Timezone);
        var price = PriceOf(a);
        return new DashboardAppointmentDto(
            a.Id,
            a.Status,
            a.SlotId,
            slot.StartsAt,
            slot.EndsAt,
            local,
            zone,
            new DashboardDoctorRefDto(doctor.Id, lang.Pick(doctor.NameAr, doctor.NameEn)),
            ToPatientRef(a.Patient!, patientPhoneVisible),
            ToService(a.Service),
            a.PatientNote,
            a.CancelledBy,
            a.CancelReason,
            a.Mode,
            price,
            a.DiscountEgp,
            Math.Max(0, price - a.DiscountEgp),
            PaymentStatusOf(a),
            DepositRequiredOf(a, price),
            DepositPaidOf(a),
            ToFamily(a.FamilyMember),
            ToInsurance(a),
            ToReview(a.Review),
            a.CheckedInAt,
            a.StartedAt,
            a.NoShowReason,
            a.NoShowNote,
            PatientLanguage: a.Patient!.PreferredLanguage,
            FollowUpDays: a.FollowUpDays,
            FollowUpOn: a.FollowUpOn);
    }

    // The number only for a caller who holds patients.phone: the reminder button reads it, and no other screen needs it.
    public PatientRefDto ToPatientRef(User user, bool patientPhoneVisible) => DeletedPatientHistory.IsAnonymous(user)
        ? new(user.Id, lang.Pick("مريض مجهول", "Anonymous patient"), "")
        : new(user.Id, user.FullName, PatientPhoneField.For(user.Phone, user.IsActive, patientPhoneVisible));

    // The fixed deposit the clinic asks for at booking (0 when deposits are off), capped at the appointment total.
    private decimal DepositRequiredOf(Appointment a, decimal price) =>
        DepositPolicy.AmountFor(a.Slot?.Doctor?.Clinic, config) is var amount and > 0
            ? Math.Min(amount, Math.Max(0, price - a.DiscountEgp))
            : 0m;

    private static decimal DepositPaidOf(Appointment a) =>
        a.Payments.Where(p => p.Kind == PaymentKind.Deposit && (p.Status is PaymentStatus.Paid or PaymentStatus.Refunding)).Sum(p => p.AmountEgp);

    // The price snapshot taken at booking; appointments that predate it fall back to the current service price / doctor fee.
    private static decimal PriceOf(Appointment a) => a.PriceEgp ?? CouponService.PriceOf(a.Slot!.Doctor!, a.Service) ?? 0m;

    public static AppointmentPaymentStatus PaymentStatusOf(Appointment a)
    {
        var live = a.Payments.Where(p => p.Status is PaymentStatus.Paid or PaymentStatus.Refunding).ToList();
        if (live.Count > 0)
        {
            // Only a deposit is paid: the balance is settled at the clinic.
            return live.All(p => p.Kind == PaymentKind.Deposit) ? AppointmentPaymentStatus.DepositPaid : AppointmentPaymentStatus.Paid;
        }

        // A visit the desk covered through a patient payment has no payment row of its own; the split is what paid it.
        var allocated = a.Allocations.Where(x => x.Payment is { Status: PaymentStatus.Paid or PaymentStatus.Refunding }).Sum(x => x.AmountEgp);
        if (allocated > 0 && allocated >= Math.Max(0, PriceOf(a) - a.DiscountEgp))
        {
            return AppointmentPaymentStatus.Paid;
        }

        if (a.Payments.Any(p => p.Status == PaymentStatus.Pending))
        {
            return AppointmentPaymentStatus.Pending;
        }

        return a.Payments.Any(p => p.Status == PaymentStatus.Refunded) ? AppointmentPaymentStatus.Refunded : AppointmentPaymentStatus.Unpaid;
    }

    private static FamilyMemberRefDto? ToFamily(FamilyMember? m) => m is null ? null : new FamilyMemberRefDto(m.Id, m.FullName, m.Relation);

    private static ReviewRefDto? ToReview(Review? r) => r is null ? null : new ReviewRefDto(r.Rating, r.Comment);

    private InsuranceRefDto? ToInsurance(Appointment a) =>
        a.InsuranceProvider is null
            ? null
            : new InsuranceRefDto(
                new InsuranceProviderRefDto(a.InsuranceProvider.Id, lang.Pick(a.InsuranceProvider.NameAr, a.InsuranceProvider.NameEn)),
                a.InsuranceMemberNumber,
                a.InsuranceStatus ?? InsuranceStatus.Pending,
                a.InsuranceNote);

    private static (DateTimeOffset Local, string Zone) Local(DateTime utc, string timezone)
    {
        var zone = ClinicTime.FindZone(timezone);
        var offset = zone.GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        return (new DateTimeOffset(ClinicTime.ToLocal(utc, zone), offset), timezone);
    }

    private ServiceRefDto? ToService(Service? s, bool pricesVisible = true) =>
        s is null ? null : new ServiceRefDto(s.Id, lang.Pick(s.NameAr, s.NameEn), s.DurationMinutes, pricesVisible ? s.PriceEgp : null);
}

/// <summary>
/// The agenda's row as the database returns it: the values the dashboard list shows, and not one column more. It is
/// turned into <see cref="DashboardAppointmentDto"/> in memory so the list answers exactly what the detail does.
/// </summary>
public sealed record DashboardListRow(
    Guid Id,
    AppointmentStatus Status,
    Guid SlotId,
    DateTime StartsAt,
    DateTime EndsAt,
    string Timezone,
    Guid DoctorId,
    string DoctorName,
    Guid PatientId,
    string? PatientName,
    string PatientPhone,
    bool PatientActive,
    Guid? ServiceId,
    string? ServiceName,
    int? ServiceMinutes,
    decimal? ServicePrice,
    string? PatientNote,
    CancelledBy? CancelledBy,
    string? CancelReason,
    AppointmentMode Mode,
    decimal? PriceEgp,
    decimal DiscountEgp,
    decimal? DoctorFee,
    Guid? FamilyMemberId,
    string? FamilyName,
    FamilyRelation? FamilyRelation,
    Guid? InsuranceProviderId,
    string? InsuranceName,
    string? InsuranceMemberNumber,
    InsuranceStatus? InsuranceStatus,
    string? InsuranceNote,
    int? ReviewRating,
    string? ReviewComment,
    DateTime? CheckedInAt,
    DateTime? StartedAt,
    NoShowReason? NoShowReason,
    string? NoShowNote,
    string PatientLanguage,
    int? FollowUpDays,
    DateOnly? FollowUpOn);

/// <summary>What the payments of one visit come to, read in one pass for a page of the agenda instead of per row.</summary>
public sealed record AppointmentPayments(
    int LiveCount,
    int LiveDeposits,
    decimal DepositPaid,
    decimal AllocatedPaid,
    bool HasPending,
    bool HasRefunded)
{
    public static readonly AppointmentPayments None = new(0, 0, 0m, 0m, false, false);
}
