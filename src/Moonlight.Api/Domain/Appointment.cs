namespace Moonlight.Api.Domain;

public class Appointment
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // The clinic this row belongs to: the query filter reads it, so no query can see another clinic's rows.
    public Guid ClinicId { get; set; }

    public Guid SlotId { get; set; }

    public Slot? Slot { get; set; }

    public Guid PatientUserId { get; set; }

    public User? Patient { get; set; }

    public Guid? ServiceId { get; set; }

    public Service? Service { get; set; }

    public AppointmentStatus Status { get; set; } = AppointmentStatus.Confirmed;

    public CancelledBy? CancelledBy { get; set; }

    public string? CancelReason { get; set; }

    public string? PatientNote { get; set; }

    // Why the patient did not turn up: the desk's picklist answer and its own words. Both are set when a visit is
    // closed as a no-show, and they stay with the appointment so the patient file and the reports can show them.
    public NoShowReason? NoShowReason { get; set; }

    public string? NoShowNote { get; set; }

    // The patient's own answer to «كيف عرفت بنا», one of ReferralSources.All. Null when they skipped it, which is the
    // normal case: the question is optional and never blocks a booking. It exists for the report only and is never
    // returned in a patient or clinic payload (F10, Ahmed, Dec 22, 2026).
    public string? ReferralSource { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime? ReminderSentAt { get; set; }

    // ---- Phase 2 (feature-gated; defaults keep the MVP behaviour) ----

    public Guid? FamilyMemberId { get; set; }

    public FamilyMember? FamilyMember { get; set; }

    public AppointmentMode Mode { get; set; } = AppointmentMode.InPerson;

    // Price snapshot taken at booking (service price, else doctor fee); null for rows that predate it.
    public decimal? PriceEgp { get; set; }

    public decimal DiscountEgp { get; set; }

    public Guid? CouponId { get; set; }

    public Guid? InsuranceProviderId { get; set; }

    public InsuranceProvider? InsuranceProvider { get; set; }

    public string? InsuranceMemberNumber { get; set; }

    public InsuranceStatus? InsuranceStatus { get; set; }

    public string? InsuranceNote { get; set; }

    public string? VideoRoomName { get; set; }

    public string? VideoPatientUrl { get; set; }

    public string? VideoHostUrl { get; set; }

    public DateTime? CheckedInAt { get; set; }

    public DateTime? StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    /// <summary>When the visit was first closed as Completed or No-show; the 24-hour correction window runs from here and a correction does not move it.</summary>
    public DateTime? ClosedAt { get; set; }

    /// <summary>The doctor's follow-up: how many days he asked for, and the clinic-local date the patient comes back on. Both null unless the visit was completed with one (F4).</summary>
    public int? FollowUpDays { get; set; }

    public DateOnly? FollowUpOn { get; set; }

    public DateTime? ReviewPromptSentAt { get; set; }

    public List<Payment> Payments { get; set; } = [];

    /// <summary>
    /// The parts of desk payments the clinic put against this visit. A visit covered this way is paid without a payment
    /// row of its own, so the visit reads as paid the same way a mark-paid visit does (Ahmed, Dec 19, 2026).
    /// </summary>
    public List<PaymentAllocation> Allocations { get; set; } = [];

    public Review? Review { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    // Maps to the Postgres xmin system column: optimistic concurrency token.
    public uint RowVersion { get; set; }
}
