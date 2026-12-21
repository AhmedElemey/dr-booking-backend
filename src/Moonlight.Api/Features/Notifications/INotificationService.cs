namespace Moonlight.Api.Features.Notifications;

// Sends patient notifications (spec section 6). Implementations must never throw: a failed notification never fails a request.
public interface INotificationService
{
    Task AppointmentConfirmedAsync(Guid appointmentId, CancellationToken ct = default);

    Task AppointmentReceivedAsync(Guid appointmentId, CancellationToken ct = default);

    Task AppointmentCancelledByClinicAsync(Guid appointmentId, CancellationToken ct = default);

    /// <summary>
    /// "The clinic did not accept the booking." A pending request the clinic turned down was never confirmed, so it is
    /// not a cancelled appointment and the message does not say it was (Ahmed, Dec 21, 2026).
    /// </summary>
    Task AppointmentDeclinedAsync(Guid appointmentId, CancellationToken ct = default);

    Task AppointmentReminderAsync(Guid appointmentId, CancellationToken ct = default);

    /// <summary>"A slot opened with Dr X on date. Book now." for one waiting-list entry.</summary>
    Task WaitingListSlotOpenedAsync(Guid waitingListEntryId, CancellationToken ct = default);

    /// <summary>"Rate your visit" after an appointment was completed.</summary>
    Task ReviewPromptAsync(Guid appointmentId, CancellationToken ct = default);

    /// <summary>"We gave back X EGP of your payment." Sent when part of a desk payment is refunded.</summary>
    Task RefundIssuedAsync(Guid paymentId, decimal amountEgp, CancellationToken ct = default);
}
