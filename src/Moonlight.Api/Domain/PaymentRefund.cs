namespace Moonlight.Api.Domain;

// Audit trail for dashboard refunds. One row per manual refund: who reversed the payment, why,
// and the method and amount that were reversed (a cash entry never reaches the provider).
public class PaymentRefund
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // The clinic the money belongs to. A refund is a clinic's row even when the system wrote it: it must never be read or
    // changed through another clinic's scope, and the payment's own clinic is the only source of truth for it.
    public Guid ClinicId { get; set; }

    public Clinic? Clinic { get; set; }

    public Guid PaymentId { get; set; }

    public Payment? Payment { get; set; }

    // Null when the system refunded on its own (a cancellation from a job); RefundedBySystem says so.
    public Guid? RefundedByUserId { get; set; }

    public User? RefundedBy { get; set; }

    public bool RefundedBySystem { get; set; }

    public PaymentMethod Method { get; set; }

    public decimal AmountEgp { get; set; }

    // The visit this refund was given back for. A refund of a whole payment names the payment's own visit; a partial
    // refund names the visit the desk picked, which is what the revenue report counts the money against.
    public Guid? AppointmentId { get; set; }

    // Set when the money was refunded out of an allocation of a payment that covered more than one thing, so the part of
    // the payment the visit was paid from is named and not only the payment.
    public Guid? PaymentAllocationId { get; set; }

    public string? Reason { get; set; }

    public DateTime CreatedAt { get; set; }
}
