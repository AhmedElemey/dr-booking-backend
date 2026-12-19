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

    public List<TreatmentPlanStage> Stages { get; set; } = [];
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
