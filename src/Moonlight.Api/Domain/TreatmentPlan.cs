namespace Moonlight.Api.Domain;

/// <summary>Where a treatment plan stands. A draft is still being written; an active plan is what the patient agreed to.</summary>
public enum TreatmentPlanStatus
{
    Draft,
    Active,
    Completed,
    Cancelled,
}

/// <summary>
/// A dental treatment plan for one patient of the clinic: the work the doctor proposes, in the order it will be done, and
/// what each piece of it costs. The plan is built from the dental chart, and every line takes its price from the clinic's
/// own price list at the moment the line is written (Ahmed, Dec 19, 2026), so a later change to the price list never
/// rewrites what the patient was quoted.
/// </summary>
public class TreatmentPlan
{
    public const int MaxTitleLength = 200;
    public const int MaxNoteLength = 2000;

    public Guid Id { get; set; } = Guid.NewGuid();

    // The clinic this row belongs to: the query filter reads it, so no query can see another clinic's plans.
    public Guid ClinicId { get; set; }

    public Guid PatientUserId { get; set; }

    /// <summary>Set when the plan is for a family member of the account holder rather than for the account holder.</summary>
    public Guid? FamilyMemberId { get; set; }

    /// <summary>The doctor whose plan this is; null when the desk wrote it.</summary>
    public Guid? DoctorId { get; set; }

    public required string Title { get; set; }

    public string? Note { get; set; }

    public TreatmentPlanStatus Status { get; set; } = TreatmentPlanStatus.Draft;

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    // The admin's discount on the plan (F8, Dec 22, 2026). The percent is what the admin typed, the amount is what it came
    // to on the plan's total when it was applied (to the piaster), and the reason and who and when are the record of it.
    // All five are empty when the plan has no discount. A discount is never money collected: it is money the clinic
    // agreed not to ask for, so the plan's total is the quote minus it.
    public const decimal PlatformMaxDiscountPercent = 50m;
    public const int MinDiscountReasonLength = 5;
    public const int MaxDiscountReasonLength = 500;

    public decimal? DiscountPercent { get; set; }

    public decimal DiscountEgp { get; set; }

    public string? DiscountReason { get; set; }

    public Guid? DiscountByUserId { get; set; }

    public DateTime? DiscountAt { get; set; }

    public List<TreatmentPlanStage> Stages { get; set; } = [];

    public List<TreatmentPlanInstallment> Installments { get; set; } = [];

    /// <summary>What the plan's lines add up to, before any discount: every priced line at its quantity, to the piaster.</summary>
    public decimal GrossTotalEgp() =>
        Math.Round(Stages.Sum(s => s.Items.Sum(i => Math.Round(i.PriceEgp * i.Quantity, 2, MidpointRounding.AwayFromZero))), 2, MidpointRounding.AwayFromZero);

    /// <summary>What the patient owes for the plan: the lines minus the admin's discount. The one figure every screen and report reads.</summary>
    public decimal NetTotalEgp() => Math.Round(GrossTotalEgp() - DiscountEgp, 2, MidpointRounding.AwayFromZero);
}

/// <summary>One stage of a plan: a visit's worth of work, or a phase the doctor wants paid for separately.</summary>
public class TreatmentPlanStage
{
    public const int MaxTitleLength = 200;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid PlanId { get; set; }

    public TreatmentPlan? Plan { get; set; }

    public required string Title { get; set; }

    public string? Note { get; set; }

    /// <summary>The order the stages are read and worked in; the title breaks a tie.</summary>
    public int SortOrder { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public List<TreatmentPlanItem> Items { get; set; } = [];
}

/// <summary>
/// One line of a plan: a treatment from the clinic's price list, on a tooth or on the mouth as a whole. The name and the
/// price are kept on the line, not read back from the price list, so the quote the patient was given stays the quote.
/// </summary>
public class TreatmentPlanItem
{
    public const int MaxQuantity = 50;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid PlanId { get; set; }

    public Guid StageId { get; set; }

    public TreatmentPlanStage? Stage { get; set; }

    /// <summary>The price-list line this treatment is billed as.</summary>
    public Guid ProcedureId { get; set; }

    /// <summary>The treatment's names as the price list had them when the line was written.</summary>
    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    /// <summary>What one of this treatment cost when the line was written.</summary>
    public decimal PriceEgp { get; set; }

    public int Quantity { get; set; } = 1;

    /// <summary>The FDI tooth this line is for; null when the line is for the mouth as a whole.</summary>
    public int? Tooth { get; set; }

    // Any of M (mesial), O (occlusal), D (distal), B (buccal), L (lingual), I (incisal); null for the whole tooth.
    public string? Surfaces { get; set; }

    public string? Note { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// One installment of a plan: what the patient owes on a day. The amount is the plan's own money, so a change to the
/// schedule is audited like the plan itself; what has been paid against it is the sum of its recorded payments.
/// </summary>
public class TreatmentPlanInstallment
{
    public const decimal MaxAmountEgp = 1_000_000m;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid PlanId { get; set; }

    public TreatmentPlan? Plan { get; set; }

    public int SortOrder { get; set; }

    /// <summary>What is due, in EGP, two decimals, always more than zero.</summary>
    public decimal AmountEgp { get; set; }

    /// <summary>The clinic-local day the money is due.</summary>
    public DateOnly DueOn { get; set; }

    /// <summary>
    /// How much of this installment the plan's discount took off, so clearing the discount gives back exactly what it
    /// took. Zero for an installment the discount never touched; the amount above is already net of it.
    /// </summary>
    public decimal DiscountEgp { get; set; }

    public string? Note { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public List<TreatmentPlanPayment> Payments { get; set; } = [];

    /// <summary>
    /// The parts of desk payments the clinic put against this installment. They are money in the same way a recorded plan
    /// payment is, so the installment's paid figure is both lists together - one ledger, not two (Ahmed, Dec 19, 2026).
    /// </summary>
    public List<PaymentAllocation> Allocations { get; set; } = [];
}

/// <summary>How the clinic took the money for a plan installment. Nothing is collected online (Ahmed, Dec 19, 2026).</summary>
public enum PlanPaymentMethod
{
    Cash,
    InstaPay,
    Wallet,
}

/// <summary>Where a recorded plan payment stands. A cancelled one keeps its row and stops counting as money in.</summary>
public enum PlanPaymentStatus
{
    Recorded,
    Cancelled,
}

/// <summary>
/// Money the clinic took against one installment of a plan: cash, InstaPay or a wallet, with an optional transfer number
/// the desk copies off the receipt. Nothing is collected online, and the row names who recorded it and when. A mistake is
/// cancelled with a reason — the row stays, so the money's history is never rewritten (Ahmed, Dec 19, 2026).
/// </summary>
public class TreatmentPlanPayment
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid PlanId { get; set; }

    public Guid InstallmentId { get; set; }

    public TreatmentPlanInstallment? Installment { get; set; }

    public decimal AmountEgp { get; set; }

    public PlanPaymentMethod Method { get; set; } = PlanPaymentMethod.Cash;

    /// <summary>The transfer number the desk copied off the InstaPay or wallet receipt; null for cash.</summary>
    public string? ReferenceNumber { get; set; }

    /// <summary>The clinic-local day the money was taken, which is the day it counts as collected.</summary>
    public DateOnly PaidOn { get; set; }

    public string? Note { get; set; }

    public Guid RecordedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public PlanPaymentStatus Status { get; set; } = PlanPaymentStatus.Recorded;

    public DateTime? CancelledAt { get; set; }

    public Guid? CancelledByUserId { get; set; }

    public string? CancelReason { get; set; }
}
