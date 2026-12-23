namespace Moonlight.Api.Domain;

/// <summary>
/// One clinic's cash box on one business day, counted and closed by whoever was at the desk (Ahmed, Dec 22, 2026). Cash
/// is the only thing counted: InstaPay and wallet are expected-only lines, because there is nothing in the drawer to
/// count for them. The row is never edited. A reopen keeps it as superseded and a new close is written on top, so the
/// history says who counted what, when, and why a day was opened again.
/// </summary>
public class CashClose
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    /// <summary>The clinic-local day this close is for.</summary>
    public DateOnly BusinessDate { get; set; }

    /// <summary>What the system expected in the drawer: cash in, less cash given back, on that day.</summary>
    public decimal ExpectedCashEgp { get; set; }

    /// <summary>What the person closing counted in the drawer.</summary>
    public decimal CountedCashEgp { get; set; }

    /// <summary>Counted minus expected. Negative means the drawer is short.</summary>
    public decimal DifferenceEgp { get; set; }

    /// <summary>What made the expected figure, kept so the history still explains itself later.</summary>
    public decimal CashPaymentsEgp { get; set; }

    public decimal PlanCashEgp { get; set; }

    public decimal CashRefundsEgp { get; set; }

    /// <summary>Expected-only lines: money the clinic took that never sat in the drawer.</summary>
    public decimal InstaPayEgp { get; set; }

    public decimal WalletEgp { get; set; }

    /// <summary>
    /// What left the clinic that day (expenses, advances, paid payslips), shown beside the difference as information.
    /// It is not subtracted from the expected cash: an expense has no payment method, so the system cannot know it left
    /// this drawer.
    /// </summary>
    public decimal MoneyOutEgp { get; set; }

    /// <summary>The closer's own words about the day, and where a gap is explained.</summary>
    public string? Note { get; set; }

    public Guid ClosedByUserId { get; set; }

    public DateTime ClosedAt { get; set; }

    /// <summary>Set when the day was opened again: this row stops being the day's close and stays in the history.</summary>
    public DateTime? SupersededAt { get; set; }

    public Guid? SupersededByUserId { get; set; }

    /// <summary>Why the day was opened again. Required by the reopen, and kept with the row it superseded.</summary>
    public string? ReopenReason { get; set; }
}
