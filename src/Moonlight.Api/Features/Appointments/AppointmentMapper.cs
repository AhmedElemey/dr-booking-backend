using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Family;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Insurance;
using Moonlight.Api.Features.Me;
using Moonlight.Api.Features.Payments;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Features.Reviews;

namespace Moonlight.Api.Features.Appointments;

public sealed class AppointmentMapper(Language lang, FeatureService features, ClinicConfig config)
{
    public static IQueryable<Appointment> WithDetails(IQueryable<Appointment> query) =>
        query.Include(a => a.Slot!).ThenInclude(s => s.Doctor!).ThenInclude(d => d.Clinic)
            .Include(a => a.Service)
            .Include(a => a.Patient)
            .Include(a => a.FamilyMember)
            .Include(a => a.InsuranceProvider)
            .Include(a => a.Review)
            .Include(a => a.Payments)
            .Include(a => a.Allocations).ThenInclude(x => x.Payment);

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
            queuePosition);
    }

    public DashboardAppointmentDto ToDashboardDto(Appointment a)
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
            ToPatientRef(a.Patient!),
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
            a.NoShowNote);
    }

    public PatientRefDto ToPatientRef(User user) => DeletedPatientHistory.IsAnonymous(user)
        ? new(user.Id, lang.Pick("مريض مجهول", "Anonymous patient"), "")
        : new(user.Id, user.FullName, user.Phone);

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
