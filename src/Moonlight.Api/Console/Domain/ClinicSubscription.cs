using Moonlight.Api.Domain;

namespace Moonlight.Api.Console.Domain;

/// <summary>How often a clinic pays for its plan: every month or every year.</summary>
public enum SubscriptionPeriod
{
    Monthly,
    Yearly,
}

/// <summary>Where a clinic's subscription stands. A cancelled one stops being due and takes no more payments.</summary>
public enum SubscriptionStatus
{
    Active,
    Cancelled,
}

/// <summary>How the clinic paid: the desk's four ways, written down by whoever took the money.</summary>
public enum SubscriptionPaymentMethod
{
    Cash,
    Transfer,
    InstaPay,
    Wallet,
}

/// <summary>
/// What a clinic pays the platform, and when the next payment is due. It is the platform's own billing record, not a
/// clinic feature: no switch, no suspension, and nothing here ever changes the clinic's status (F12, Dec 22, 2026).
/// A plan name and its price are the platform's, entered from the console: nothing is seeded.
/// </summary>
public class ClinicSubscription
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>One subscription per clinic: the console corrects the row rather than adding another.</summary>
    public Guid ClinicId { get; set; }

    public Clinic? Clinic { get; set; }

    public required string PlanName { get; set; }

    public decimal AmountEgp { get; set; }

    public SubscriptionPeriod Period { get; set; } = SubscriptionPeriod.Monthly;

    /// <summary>The clinic-local day the plan started.</summary>
    public DateOnly StartsOn { get; set; }

    /// <summary>
    /// The clinic-local day the next payment is due. A recorded payment moves it one period forward from this day, never
    /// from the day the money arrived, so paying late never quietly shortens the next period.
    /// </summary>
    public DateOnly RenewsOn { get; set; }

    public SubscriptionStatus Status { get; set; } = SubscriptionStatus.Active;

    public string? Note { get; set; }

    /// <summary>
    /// The renewal day this subscription was last flagged due for, written by the daily check and cleared when a payment
    /// moves the renewal. It is a mark and nothing more: nothing suspends a clinic, messages one, or switches anything
    /// off because of it (F12.2, Dec 22, 2026).
    /// </summary>
    public DateOnly? DueFlaggedOn { get; set; }

    /// <summary>When the check wrote that mark.</summary>
    public DateTime? DueFlaggedAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public List<ClinicSubscriptionPayment> Payments { get; set; } = [];
}

/// <summary>
/// Money the platform took from a clinic for its subscription, recorded by hand from the console. The row keeps who
/// recorded it and when, and is never edited: a mistake is corrected by recording what actually happened.
/// </summary>
public class ClinicSubscriptionPayment
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid SubscriptionId { get; set; }

    public ClinicSubscription? Subscription { get; set; }

    public decimal AmountEgp { get; set; }

    /// <summary>The clinic-local day the money was taken.</summary>
    public DateOnly PaidOn { get; set; }

    public SubscriptionPaymentMethod Method { get; set; } = SubscriptionPaymentMethod.Cash;

    /// <summary>The transfer's own number, when the payment came by InstaPay, wallet or a bank transfer.</summary>
    public string? Reference { get; set; }

    public string? Note { get; set; }

    public Guid RecordedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }
}
