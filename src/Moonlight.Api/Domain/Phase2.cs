namespace Moonlight.Api.Domain;

// Phase 2 entities (docs/FEATURES-PHASE2.md). Enums are stored as strings like the rest of the schema.

public enum HolidaySource
{
    Manual,
    EgyptPublic,
}

public class ClinicHoliday
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public DateOnly Date { get; set; }

    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    public HolidaySource Source { get; set; }
}

/// <summary>One weekly window of a working-hours template (stored inside the template's jsonb column).</summary>
public class WorkingHoursRule
{
    public DayOfWeek DayOfWeek { get; set; }

    public string Start { get; set; } = "";

    public string End { get; set; } = "";
}

public class WorkingHoursTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public required string Name { get; set; }

    public int SlotMinutes { get; set; }

    public List<WorkingHoursRule> Rules { get; set; } = [];
}

public enum WaitingListStatus
{
    Waiting,
    Notified,
    Booked,
    Cancelled,
    Expired,
}

public class WaitingListEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // The clinic this row belongs to: the query filter reads it, so no query can see another clinic's rows.
    public Guid ClinicId { get; set; }

    public Guid PatientUserId { get; set; }

    public User? Patient { get; set; }

    public Guid? FamilyMemberId { get; set; }

    public Guid DoctorId { get; set; }

    public Doctor? Doctor { get; set; }

    public DateOnly Date { get; set; }

    public Guid? ServiceId { get; set; }

    public WaitingListStatus Status { get; set; } = WaitingListStatus.Waiting;

    public DateTime? NotifiedAt { get; set; }

    public DateTime CreatedAt { get; set; }
}

public enum FamilyRelation
{
    Child,
    Spouse,
    Parent,
    Sibling,
    Other,
}

public enum Gender
{
    Male,
    Female,
}

public class FamilyMember
{
    public const int MaxPerOwner = 10;

    // A name a person can read back and a receipt can print: longer than this is a paste, not a name.
    public const int MaxNameLength = 100;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OwnerUserId { get; set; }

    public required string FullName { get; set; }

    public FamilyRelation Relation { get; set; }

    public DateOnly? DateOfBirth { get; set; }

    public Gender? Gender { get; set; }

    public DateTime CreatedAt { get; set; }

    // Soft delete: clinic records and appointments keep pointing at the member; hidden from the patient's lists and booking.
    public DateTime? DeletedAt { get; set; }
}

public enum MessageChannel
{
    Push,
    Sms,
    WhatsApp,
}

public enum MessageStatus
{
    Sent,
    Failed,
}

public class OutboundMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public MessageChannel Channel { get; set; }

    public required string To { get; set; }

    public Guid? UserId { get; set; }

    // Clinic the message is about (for staff scoping of the outbox); null for platform-level messages.
    public Guid? ClinicId { get; set; }

    public required string Kind { get; set; }

    public required string Body { get; set; }

    public MessageStatus Status { get; set; }

    public string? ProviderRef { get; set; }

    public string? Error { get; set; }

    public DateTime CreatedAt { get; set; }
}

public enum PaymentStatus
{
    Pending,
    Paid,
    Failed,
    Refunded,
    Cancelled,

    // A refund is in flight (claimed before the provider is called); counts as paid for the appointment.
    Refunding,
}

public enum PaymentMethod
{
    Online,
    Cash,

    /// <summary>Paid from the patient's bank app at the desk. The clinic only writes down what it received.</summary>
    InstaPay,

    /// <summary>Paid from a phone wallet at the desk. Recorded the same way, never confirmed by a provider.</summary>
    Wallet,
}

/// <summary>What a payment covers: the full visit price, or a booking deposit (the rest is settled at the clinic).</summary>
public enum PaymentKind
{
    Full,
    Deposit,
}

/// <summary>What the appointment DTOs report: Unpaid when there is no live payment, DepositPaid when only a booking deposit is paid (the rest is settled at the clinic).</summary>
public enum AppointmentPaymentStatus
{
    Unpaid,
    Pending,
    Paid,
    Refunded,
    DepositPaid,
}

public class Payment
{
    /// <summary>
    /// The most one payment can carry. The column holds two more digits, and a request past this came back as a 500 that
    /// told the desk nothing, so the cap is checked in the service before the row is written (B26, Dec 24, 2026: the
    /// owner's own number).
    /// </summary>
    public const decimal MaxAmountEgp = 1_000_000m;

    public Guid Id { get; set; } = Guid.NewGuid();

    // The clinic this row belongs to: the query filter reads it, so no query can see another clinic's rows.
    public Guid ClinicId { get; set; }

    // Null when the money was taken against a treatment plan or kept as the patient's credit rather than for one visit.
    public Guid? AppointmentId { get; set; }

    public Appointment? Appointment { get; set; }

    /// <summary>
    /// Whose money this is, set on every desk payment so a payment that covers a plan or leaves credit still belongs to
    /// somebody. Rows written before this column fall back to their appointment's patient.
    /// </summary>
    public Guid? PatientUserId { get; set; }

    public decimal AmountEgp { get; set; }

    /// <summary>
    /// The part of this payment the clinic has already given back, in EGP. A partial refund adds to it and leaves the
    /// payment Paid; the payment becomes Refunded only when it reaches the amount, so a visit that was partly refunded
    /// still reads as paid (Ahmed, Dec 21, 2026).
    /// </summary>
    public decimal RefundedEgp { get; set; }

    /// <summary>
    /// The part of the amount the desk could not put against anything the patient owed: it stays with the clinic as the
    /// patient's credit and is spent by the next charge (Ahmed, Dec 19, 2026).
    /// </summary>
    public decimal CreditEgp { get; set; }

    public PaymentStatus Status { get; set; } = PaymentStatus.Pending;

    public PaymentMethod Method { get; set; }

    // Rows that predate deposits are Full.
    public PaymentKind Kind { get; set; } = PaymentKind.Full;

    public required string Provider { get; set; }

    public string? ProviderRef { get; set; }

    // Provider-side transaction id (needed to refund); set by the webhook.
    public string? ProviderTransactionId { get; set; }

    // The transfer's own number, typed by whoever took the money, for InstaPay and wallet payments. Optional: the desk
    // often has nothing to type. Nothing here is checked against a provider.
    public string? TransactionRef { get; set; }

    // Who recorded the money at the desk. Null on online payments, which the provider records.
    public Guid? RecordedByUserId { get; set; }

    public string? ReturnUrl { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? PaidAt { get; set; }

    public DateTime? RefundedAt { get; set; }
}

/// <summary>
/// What one payment was put against: an appointment, a treatment-plan installment, or neither when the money is the
/// patient's credit. The payment row carries the amount; these rows carry the split, so a payment of 1,000 that clears a
/// 300 visit and a 700 installment is one payment and two rows here (Ahmed, Dec 19, 2026).
/// </summary>
public class PaymentAllocation
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // The clinic this row belongs to: the query filter reads it, so no query can see another clinic's rows.
    public Guid ClinicId { get; set; }

    public Guid PaymentId { get; set; }

    public Payment? Payment { get; set; }

    public Guid? AppointmentId { get; set; }

    public Appointment? Appointment { get; set; }

    public Guid? InstallmentId { get; set; }

    public TreatmentPlanInstallment? Installment { get; set; }

    public decimal AmountEgp { get; set; }

    public DateTime CreatedAt { get; set; }
}

public enum InsuranceStatus
{
    Pending,
    Approved,
    Rejected,
}

public class InsuranceProvider
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    public bool IsActive { get; set; } = true;
}

public class DoctorInsuranceProvider
{
    public Guid DoctorId { get; set; }

    public Guid InsuranceProviderId { get; set; }

    public InsuranceProvider? InsuranceProvider { get; set; }
}

public class PatientMedicalInfo
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PatientUserId { get; set; }

    public Guid? FamilyMemberId { get; set; }

    public string? BloodType { get; set; }

    public string? Allergies { get; set; }

    public string? ChronicConditions { get; set; }

    public string? Medications { get; set; }

    public DateTime UpdatedAt { get; set; }
}

public enum RecordKind
{
    Note,
    Diagnosis,
    Prescription,
    Attachment,

    // An x-ray or other imaging the clinic filed for the patient: a picture or a PDF, the same files the upload
    // already accepts. It is an attachment with a name of its own, so the patient file can show imaging apart from
    // ordinary paperwork.
    Xray,

    // A signed consent form. Once its signed image is attached the entry is locked: it can not be edited, deleted or replaced.
    Consent,

    // A voice note recorded during the visit. Its audio rides the same private file storage as the other attachments;
    // the kind exists so the record can show a player instead of a download link (Ahmed, Dec 19, 2026).
    VoiceNote,
}

public class PatientRecordEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PatientUserId { get; set; }

    public Guid? FamilyMemberId { get; set; }

    public Guid? AppointmentId { get; set; }

    public Guid? DoctorId { get; set; }

    // The clinic of the author: entries are only visible to the dashboard of that clinic.
    public Guid ClinicId { get; set; }

    public Guid AuthorUserId { get; set; }

    public RecordKind Kind { get; set; }

    public required string Title { get; set; }

    public string? Body { get; set; }

    // Key of the private file (see IRecordFileStorage); served only through the authorized attachment endpoints.
    public string? AttachmentFile { get; set; }

    public string? AttachmentContentType { get; set; }

    public bool VisibleToPatient { get; set; }

    // A consent for a child family member is signed by the guardian (the account owner). Set by the server.
    public bool SignedByGuardian { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

public enum ReviewStatus
{
    Published,
    Hidden,
}

public class Review
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // The clinic this row belongs to: the query filter reads it, so no query can see another clinic's rows.
    public Guid ClinicId { get; set; }

    public Guid AppointmentId { get; set; }

    public Guid DoctorId { get; set; }

    public Doctor? Doctor { get; set; }

    public Guid PatientUserId { get; set; }

    public User? Patient { get; set; }

    public int Rating { get; set; }

    public string? Comment { get; set; }

    public ReviewStatus Status { get; set; } = ReviewStatus.Published;

    public string? Reply { get; set; }

    public DateTime? RepliedAt { get; set; }

    public DateTime CreatedAt { get; set; }
}

public enum CouponDiscountType
{
    Percent,
    Fixed,
}

public class Coupon
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid? ClinicId { get; set; }

    public required string Code { get; set; }

    public required string TitleAr { get; set; }

    public required string TitleEn { get; set; }

    public string? DescriptionAr { get; set; }

    public string? DescriptionEn { get; set; }

    public CouponDiscountType DiscountType { get; set; }

    public decimal Value { get; set; }

    public decimal? MaxDiscountEgp { get; set; }

    // Clinic-local dates, both inclusive.
    public DateOnly ValidFrom { get; set; }

    public DateOnly ValidTo { get; set; }

    public int? MaxRedemptions { get; set; }

    public int PerPatientLimit { get; set; } = 1;

    public Guid? DoctorId { get; set; }

    public Guid? ServiceId { get; set; }

    public bool IsPublic { get; set; }

    public bool IsActive { get; set; } = true;

    public int RedemptionsCount { get; set; }

    // Who pays for the discount. A clinic's own coupon is the clinic's; a platform coupon is the platform's, which only
    // matters for reports: the patient pays the reduced price at the clinic either way.
    public CouponFunding Funding { get; set; } = CouponFunding.Clinic;

    // A platform coupon (no clinic of its own) works at every clinic when this is set, and only at the clinics listed in
    // coupon_clinics when it is not. A clinic's own coupon ignores both.
    public bool AppliesToAllClinics { get; set; }

    /// <summary>
    /// The code is for a first booking only: a clinic coupon means the patient's first booking at that clinic, a platform
    /// coupon means the first booking anywhere on the platform. It is counted per account, family members included, and a
    /// booking that was cancelled or rejected does not count against it (Ahmed, Dec 22, 2026).
    /// </summary>
    public bool FirstBookingOnly { get; set; }

    public DateTime CreatedAt { get; set; }

    public List<CouponClinic> Clinics { get; set; } = [];
}

/// <summary>Who carries the discount: the clinic that sells the visit, or the platform running the offer.</summary>
public enum CouponFunding
{
    Clinic,
    Platform,
}

/// <summary>One clinic a platform coupon was given to, when it is not for every clinic.</summary>
public class CouponClinic
{
    public Guid CouponId { get; set; }

    public Guid ClinicId { get; set; }
}

public class CouponRedemption
{
    public Guid CouponId { get; set; }

    public Guid AppointmentId { get; set; }

    public Guid PatientUserId { get; set; }

    public decimal DiscountEgp { get; set; }

    // The coupon's funding when it was used, copied so a report never changes because the coupon was edited afterwards.
    public CouponFunding Funding { get; set; }

    public DateTime CreatedAt { get; set; }
}

public enum RecallChannel
{
    Auto,
    Sms,
    WhatsApp,
    Push,
}

public enum RecallMode
{
    OneOff,
    Recurring,
}

public enum RecallSendStatus
{
    Sent,
    Failed,
    Skipped,
}

public class RecallCampaign
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public required string Name { get; set; }

    public required string MessageAr { get; set; }

    public required string MessageEn { get; set; }

    public RecallChannel Channel { get; set; }

    public int MonthsSinceLastVisit { get; set; }

    public Guid? DoctorId { get; set; }

    public Guid? ServiceId { get; set; }

    public RecallMode Mode { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTime? LastRunAt { get; set; }

    public DateTime CreatedAt { get; set; }
}

public class RecallSend
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid CampaignId { get; set; }

    public Guid PatientUserId { get; set; }

    public RecallChannel Channel { get; set; }

    public RecallSendStatus Status { get; set; }

    public DateTime SentAt { get; set; }
}

public enum AppointmentMode
{
    InPerson,
    Video,
}

public enum ToothCondition
{
    Caries,
    Filling,
    Crown,
    RootCanal,
    Implant,
    Bridge,
    Veneer,
    Sealant,
    Fracture,
    Missing,
    Extracted,
    Other,
}

public enum ToothEntryStatus
{
    Planned,
    InProgress,
    Done,
}

// One finding or treatment on a tooth. The chart of a patient is the list of these entries; the newest entries per tooth
// are the current state and the older ones are that tooth's history. Teeth use FDI numbering (11-48 adult, 51-85 child).
public class ToothEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PatientUserId { get; set; }

    public Guid? FamilyMemberId { get; set; }

    public Guid? AppointmentId { get; set; }

    public Guid? DoctorId { get; set; }

    public Guid ClinicId { get; set; }

    public Guid AuthorUserId { get; set; }

    /// <summary>The clinic's price-list line this work is billed as, when the desk picked one.</summary>
    public Guid? ProcedureId { get; set; }

    /// <summary>
    /// What the treatment cost when this entry was written. A snapshot, not a lookup: a later change to the clinic's
    /// price list must never rewrite the price of work that was already planned or done.
    /// </summary>
    public decimal? PriceEgp { get; set; }

    public int Tooth { get; set; }

    // Any of M (mesial), O (occlusal), D (distal), B (buccal), L (lingual), I (incisal); null for the whole tooth.
    public string? Surfaces { get; set; }

    public ToothCondition Condition { get; set; }

    public ToothEntryStatus Status { get; set; }

    public string? Note { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>Where a lab order stands, from the desk writing it down to the crown coming back and going in.</summary>
public enum LabOrderStatus
{
    /// <summary>Written down, not sent to the lab yet.</summary>
    Draft,

    /// <summary>At the lab.</summary>
    Sent,

    /// <summary>Back from the lab, not fitted yet.</summary>
    Received,

    /// <summary>Fitted in the patient's mouth. The end of the order.</summary>
    Fitted,

    /// <summary>Dropped: the patient changed their mind or the work was redone. Kept for the record.</summary>
    Cancelled,
}

/// <summary>
/// Work a clinic sends to a dental lab for one patient: what it is, which tooth, which lab, when it is due and what it
/// costs. The lab is a name the clinic types, not a directory: the platform does not talk to labs.
/// </summary>
public class LabOrder
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid PatientUserId { get; set; }

    public User? Patient { get; set; }

    public Guid? FamilyMemberId { get; set; }

    /// <summary>The doctor the work is for. Null when the desk wrote it down without one.</summary>
    public Guid? DoctorId { get; set; }

    public Doctor? Doctor { get; set; }

    /// <summary>The visit it came out of, when it came out of one.</summary>
    public Guid? AppointmentId { get; set; }

    /// <summary>The tooth number, in the same numbering the chart uses. Null for work that is not on one tooth.</summary>
    public int? Tooth { get; set; }

    /// <summary>What the lab is making, in the clinic's own words (crown, bridge, denture...).</summary>
    public required string WorkType { get; set; }

    public string? LabName { get; set; }

    public DateOnly? DueOn { get; set; }

    public LabOrderStatus Status { get; set; } = LabOrderStatus.Draft;

    /// <summary>What the lab charges, in EGP. Null when the price is not settled yet.</summary>
    public decimal? CostEgp { get; set; }

    public string? Note { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>Where a clinic's offer stands on the platform home screen. The coupon keeps working in booking whatever this says.</summary>
public enum HomeOfferState
{
    Pending,
    Approved,
    Hidden,
}

/// <summary>
/// One clinic offer's place on the home screen: whether it shows there, in what order, and from when to when. The coupon
/// keeps its own validity dates; this row only decides display, so hiding an offer never changes the discount it carries.
/// </summary>
public class HomeOffer
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid CouponId { get; set; }

    // The coupon's clinic, copied here so the row is clinic-owned like every other row and the clinic scope filter applies.
    public Guid? ClinicId { get; set; }

    public HomeOfferState State { get; set; } = HomeOfferState.Pending;

    // The console's own order: lower first. Ties fall to the newest row.
    public int SortOrder { get; set; }

    // Display window only, independent of the coupon's own dates. Null on either side is open-ended.
    public DateTime? StartsAt { get; set; }

    public DateTime? EndsAt { get; set; }

    /// <summary>Optional banner, stored like doctor photos. Null keeps the card the app and the site draw today.</summary>
    public string? BannerUrl { get; set; }

    public DateTime CreatedAt { get; set; }

    // Who decided the current state, as the console audit trail names them (their email).
    public string? DecidedBy { get; set; }

    public DateTime? DecidedAt { get; set; }

    /// <summary>
    /// The console's short reason when it hides an offer, shown to the clinic in its dashboard. Null on approval, because
    /// the clinic then knows why the offer is on the home screen.
    /// </summary>
    public string? DecisionNote { get; set; }
}
