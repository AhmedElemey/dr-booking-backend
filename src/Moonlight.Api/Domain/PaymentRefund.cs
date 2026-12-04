namespace Moonlight.Api.Domain;

// Audit trail for dashboard refunds. One row per manual refund: who reversed the payment, why,
// and the method and amount that were reversed (a cash entry never reaches the provider).
public class PaymentRefund
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PaymentId { get; set; }

    public Payment? Payment { get; set; }

    // Null when the system refunded on its own (a cancellation from a job); RefundedBySystem says so.
    public Guid? RefundedByUserId { get; set; }

    public User? RefundedBy { get; set; }

    public bool RefundedBySystem { get; set; }

    public PaymentMethod Method { get; set; }

    public decimal AmountEgp { get; set; }

    public string? Reason { get; set; }

    public DateTime CreatedAt { get; set; }
}
