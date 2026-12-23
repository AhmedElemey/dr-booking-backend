using Moonlight.Api.Domain;
using Moonlight.Api.Features.Family;
using Moonlight.Api.Features.Insurance;
using Moonlight.Api.Features.Reviews;

namespace Moonlight.Api.Features.Appointments;

/// <summary>
/// Book a slot. The optional fields belong to Phase 2 features and are ignored while the feature is off:
/// <c>familyMemberId</c> (familyAccounts), <c>insurance</c> (insurance), <c>couponCode</c> (promotions), <c>mode</c> (videoConsultation).
/// </summary>
public sealed record BookAppointmentDto(
    Guid? SlotId,
    Guid? ServiceId,
    string? PatientNote,
    Guid? FamilyMemberId = null,
    InsuranceBookingDto? Insurance = null,
    string? CouponCode = null,
    AppointmentMode? Mode = null,
    // «كيف عرفت بنا»: optional, one of ReferralSources.All, and dropped (stored null) while the clinic's referralSource
    // switch is off. An unknown code is still a 400, because that is a client bug and not a switch timing race.
    string? ReferralSource = null);

public sealed record CancelAppointmentDto(string? Reason);

// Staff correction of a mistaken terminal status; ToStatus is "Completed" or "NoShow".
public sealed record CorrectStatusDto(string? ToStatus, string? Reason);

/// <summary>
/// What the desk sends when it closes a visit as a no-show: the picklist answer and, when it wants, its own words.
/// Both are optional so a client that sends nothing still closes the visit as before.
/// </summary>
public sealed record NoShowRequestDto(string? Reason = null, string? Note = null);

/// <summary>
/// The body a complete call may carry. Optional and empty by default, so a dashboard build that sends nothing keeps
/// today's call; <c>followUpDays</c> is the doctor's follow-up, 1 to 365 clinic-local days (F4).
/// </summary>
public sealed record CompleteAppointmentDto(int? FollowUpDays = null);

public sealed record RescheduleAppointmentDto(Guid? SlotId);

public sealed record DoctorRefDto(Guid Id, string? Slug, string Name, string? PhotoUrl);

public sealed record ClinicRefDto(Guid Id, string Name, string Address, string Phone, double? Latitude, double? Longitude);

public sealed record ServiceRefDto(Guid Id, string Name, int DurationMinutes, decimal? PriceEgp);

public sealed record PatientRefDto(Guid Id, string? FullName, string Phone);

public sealed record DashboardDoctorRefDto(Guid Id, string Name);

/// <summary>
/// Patient-facing appointment. Doctor, clinic and times come from the slot. The amounts are null while the doctor hides
/// his prices: the clinic's own view is <see cref="DashboardAppointmentDto"/> and keeps the real numbers.
/// </summary>
public sealed record AppointmentDto(
    Guid Id,
    AppointmentStatus Status,
    Guid SlotId,
    DateTime StartsAt,
    DateTime EndsAt,
    DateTimeOffset StartsAtLocal,
    string Timezone,
    DoctorRefDto Doctor,
    ClinicRefDto Clinic,
    ServiceRefDto? Service,
    string? PatientNote,
    CancelledBy? CancelledBy,
    string? CancelReason,
    AppointmentMode Mode,
    decimal? PriceEgp,
    decimal? DiscountEgp,
    decimal? TotalEgp,
    AppointmentPaymentStatus PaymentStatus,
    decimal DepositRequiredEgp,
    decimal DepositPaidEgp,
    FamilyMemberRefDto? FamilyMember,
    InsuranceRefDto? Insurance,
    bool CanReview,
    ReviewRefDto? Review,
    int? QueuePosition = null,
    // The patient reads the follow-up their doctor set on their own visit (F4).
    int? FollowUpDays = null,
    DateOnly? FollowUpOn = null);

/// <summary>Dashboard appointment: the clinic block is replaced by the patient.</summary>
public sealed record DashboardAppointmentDto(
    Guid Id,
    AppointmentStatus Status,
    Guid SlotId,
    DateTime StartsAt,
    DateTime EndsAt,
    DateTimeOffset StartsAtLocal,
    string Timezone,
    DashboardDoctorRefDto Doctor,
    PatientRefDto Patient,
    ServiceRefDto? Service,
    string? PatientNote,
    CancelledBy? CancelledBy,
    string? CancelReason,
    AppointmentMode Mode,
    decimal PriceEgp,
    decimal DiscountEgp,
    decimal TotalEgp,
    AppointmentPaymentStatus PaymentStatus,
    decimal DepositRequiredEgp,
    decimal DepositPaidEgp,
    FamilyMemberRefDto? FamilyMember,
    InsuranceRefDto? Insurance,
    ReviewRefDto? Review,
    DateTime? CheckedInAt = null,
    DateTime? StartedAt = null,
    NoShowReason? NoShowReason = null,
    string? NoShowNote = null,
    // The clinic has this patient blocked right now, and its block switch is on: the agenda and the patient list mark the
    // row. The reason is the admin's to read and is never part of this shape (Ahmed, Dec 21, 2026).
    bool Blocked = false,
    // The language the patient reads in, so the desk's WhatsApp reminder is worded in it rather than in the clinic's
    // (F1.2). Only this payload carries it: it exists to word one message, not to describe the patient.
    string? PatientLanguage = null,
    // The doctor's follow-up on a completed visit: the days he asked for and the clinic-local date it falls on (F4).
    int? FollowUpDays = null,
    DateOnly? FollowUpOn = null);

public sealed record DashboardBookAppointmentDto(
    Guid? SlotId,
    Guid? ServiceId,
    string? PatientPhone,
    string? PatientName,
    string? PatientNote,
    AppointmentMode? Mode = null,
    InsuranceBookingDto? Insurance = null,
    // The desk may record the answer the patient gave on the phone; it is never shown back on the visit.
    string? ReferralSource = null);

/// <summary>One row of the clinic's live queue for today.</summary>
public sealed record DashboardQueueEntryDto(DashboardAppointmentDto Appointment, int Position);

// A visit a patient's account deletion took out of the diary. The doctor is named because the strip that shows these
// sits in the clinic's own diary: without him the row says an appointment went away and not whose.
public sealed record AppointmentDeletionNoticeDto(Guid AppointmentId, Guid DoctorId, string DoctorName, DateTime StartsAt, DateTime CreatedAt);
