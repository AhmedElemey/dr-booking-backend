namespace Moonlight.Api.Domain;

/// <summary>Where an expense stands. A recorded row is money the clinic spent; a voided one no longer counts.</summary>
public enum ExpenseStatus
{
    Recorded,

    /// <summary>Undone with a reason. The row stays so the trail keeps its shape; it stops counting as money out.</summary>
    Voided,
}

/// <summary>
/// A kind of spending the clinic keeps track of. Every clinic starts with the owner's five (decision 14) and adds its
/// own. The salaries category is the system one: payroll writes the automatic row into it, and a hand-written row there
/// is refused so a month's salaries cannot be counted twice.
/// </summary>
public class ClinicExpenseCategory
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    /// <summary>What the clinic calls this kind of spending, as it typed it.</summary>
    public required string Name { get; set; }

    /// <summary>Seeded by the system, not added by the clinic. Only the salaries one carries behaviour.</summary>
    public bool IsSystem { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>Which way stock moved: received from a supplier, used on a patient, or counted again.</summary>
public enum InventoryMovementKind
{
    /// <summary>Arrived at the clinic.</summary>
    In,

    /// <summary>Used up, on a patient or otherwise.</summary>
    Out,

    /// <summary>A stock count that corrects the quantity to what is really on the shelf.</summary>
    Adjustment,
}

/// <summary>
/// Something the clinic keeps on the shelf: materials, consumables, whatever it wants to count. The clinic writes its own
/// names and units; nothing here is a catalogue the platform supplies.
/// </summary>
public class InventoryItem
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    /// <summary>What the clinic calls it, as it typed it.</summary>
    public required string Name { get; set; }

    /// <summary>The unit it counts in: box, piece, syringe, whatever the clinic says.</summary>
    public string? Unit { get; set; }

    /// <summary>How much is on the shelf now, kept in step with the movements.</summary>
    public decimal Quantity { get; set; }

    /// <summary>Below this the item shows up as needing a purchase. Zero means the clinic set no threshold.</summary>
    public decimal MinQuantity { get; set; }

    public bool IsActive { get; set; } = true;

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// One movement of one item. Money and stock change together only when a purchase records the expense, which is a separate
/// row the clinic's books read. Nothing here is deleted; a mistake is corrected by another movement.
/// </summary>
public class InventoryMovement
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid ItemId { get; set; }

    public InventoryItem? Item { get; set; }

    public InventoryMovementKind Kind { get; set; }

    /// <summary>How much moved, always positive: the kind says which way.</summary>
    public decimal Quantity { get; set; }

    /// <summary>What the shelf held after this movement, so a later count can be checked against the trail.</summary>
    public decimal BalanceAfter { get; set; }

    /// <summary>The visit the material was used on, when the desk says so.</summary>
    public Guid? AppointmentId { get; set; }

    public string? Note { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Money the clinic spent, on a day, in one of its categories. A row payroll writes when a payslip is marked paid is the
/// automatic salaries expense: <see cref="PayslipId"/> says which month it belongs to, and the money-out view leaves it
/// out of the expenses total because the payslip's net already counts that money. Nothing here is deleted: a mistake is
/// voided with a reason.
/// </summary>
public class ClinicExpense
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid CategoryId { get; set; }

    /// <summary>What was spent, in EGP, two decimals, always more than zero.</summary>
    public decimal AmountEgp { get; set; }

    /// <summary>The clinic-local day the money left: the day it counts as money out.</summary>
    public DateOnly SpentOn { get; set; }

    public string? Note { get; set; }

    /// <summary>
    /// The receipt the admin attached, if any: the key in the private bucket, what it was called when it was uploaded, its
    /// type and its size. The bucket is never public, so the file is only ever read back through the API.
    /// </summary>
    public string? ReceiptFile { get; set; }

    public string? ReceiptContentType { get; set; }

    public string? ReceiptFileName { get; set; }

    public long? ReceiptBytes { get; set; }

    public DateTime? ReceiptUploadedAt { get; set; }

    /// <summary>Set only on the automatic salaries row, to the payslip whose month it records.</summary>
    public Guid? PayslipId { get; set; }

    /// <summary>Set only on the row a lab order writes, to the order whose cost it records.</summary>
    public Guid? LabOrderId { get; set; }

    /// <summary>Set only on the row a material purchase writes, to the movement that brought the stock in.</summary>
    public Guid? InventoryMovementId { get; set; }

    public ExpenseStatus Status { get; set; } = ExpenseStatus.Recorded;

    public DateTime? VoidedAt { get; set; }

    public string? VoidedReason { get; set; }

    public Guid? VoidedByUserId { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
