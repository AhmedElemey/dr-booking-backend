using System.Globalization;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Notifications;

// Push (FCM) to every device token of the patient; SMS only when enabled (Sms:NotificationsEnabled or the smsNotifications
// feature) and the patient has no device token or pushes are off; WhatsApp too when whatsappReminders is on and the patient
// opted in. Every attempt lands in the outbox (see MessageDispatcher).
public sealed class NotificationService(
    MoonlightDbContext db,
    MessageDispatcher dispatcher,
    FeatureService features,
    ILogger<NotificationService> logger) : INotificationService
{
    public Task AppointmentConfirmedAsync(Guid appointmentId, CancellationToken ct = default) =>
        SendAsync(appointmentId, NotificationKind.Confirmed, ct);

    public Task AppointmentReceivedAsync(Guid appointmentId, CancellationToken ct = default) =>
        SendAsync(appointmentId, NotificationKind.Received, ct);

    public Task AppointmentCancelledByClinicAsync(Guid appointmentId, CancellationToken ct = default) =>
        SendAsync(appointmentId, NotificationKind.CancelledByClinic, ct);

    public Task AppointmentDeclinedAsync(Guid appointmentId, CancellationToken ct = default) =>
        SendAsync(appointmentId, NotificationKind.Declined, ct);

    public Task AppointmentReminderAsync(Guid appointmentId, CancellationToken ct = default) =>
        SendAsync(appointmentId, NotificationKind.Reminder, ct);

    public Task ReviewPromptAsync(Guid appointmentId, CancellationToken ct = default) =>
        SendAsync(appointmentId, NotificationKind.ReviewPrompt, ct);

    /// <summary>
    /// Part of a payment was given back. The patient hears it over the same channels as the other booking messages, and
    /// the message says the amount and the clinic, never why the money went back.
    /// </summary>
    public async Task RefundIssuedAsync(Guid paymentId, decimal amountEgp, CancellationToken ct = default)
    {
        try
        {
            var payment = await db.Payments.AsNoTracking()
                .Include(p => p.Appointment!).ThenInclude(a => a.Slot!).ThenInclude(s => s.Doctor!).ThenInclude(d => d.Clinic)
                .Include(p => p.Appointment!).ThenInclude(a => a.Patient)
                .FirstOrDefaultAsync(p => p.Id == paymentId, ct);
            if (payment is null)
            {
                return;
            }

            // A payment taken against the patient rather than against one visit names them in its own column.
            var patient = payment.Appointment?.Patient
                ?? (payment.PatientUserId is { } patientId
                    ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == patientId, ct)
                    : null);
            if (patient is null)
            {
                return;
            }

            var clinic = payment.Appointment?.Slot?.Doctor?.Clinic
                ?? await db.Clinics.AsNoTracking().FirstOrDefaultAsync(c => c.Id == payment.ClinicId, ct);
            var english = patient.PreferredLanguage == "en";
            var amount = amountEgp.ToString("0.00", CultureInfo.InvariantCulture);
            var clinicName = clinic is null ? "" : (english ? clinic.NameEn : clinic.NameAr);
            var content = new OutboundContent(
                "payment.refunded",
                english ? "Refund issued" : "تم استرداد مبلغ",
                english
                    ? $"{amount} EGP of your payment at {clinicName} was given back. Contact the clinic if you have a question."
                    : $"تم استرداد {amount} جنيه من دفعتك في {clinicName}. إذا كان لديك سؤال، فتواصل مع العيادة.",
                new Dictionary<string, string>
                {
                    ["type"] = "payment.refunded",
                    ["paymentId"] = payment.Id.ToString(),
                    ["amountEgp"] = amount,
                },
                [amount, clinicName]);
            await dispatcher.SendAsync(patient, payment.ClinicId, content, pushEnabled: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to send the refund notification for payment {PaymentId}.", paymentId);
        }
    }

    public async Task WaitingListSlotOpenedAsync(Guid waitingListEntryId, CancellationToken ct = default)
    {
        try
        {
            var entry = await db.WaitingListEntries.AsNoTracking()
                .Include(w => w.Patient)
                .Include(w => w.Doctor!).ThenInclude(d => d.Clinic)
                .FirstOrDefaultAsync(w => w.Id == waitingListEntryId, ct);
            if (entry?.Patient is null || entry.Doctor is null)
            {
                return;
            }

            var english = entry.Patient.PreferredLanguage == "en";
            var doctorName = english ? entry.Doctor.NameEn : entry.Doctor.NameAr;
            var date = entry.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var content = new OutboundContent(
                "waitlist.slot-opened",
                english ? "A slot opened" : "تم فتح موعد",
                english ? $"A slot opened with {doctorName} on {date}. Book now." : $"تم فتح موعد مع {doctorName} يوم {date}. احجز الآن.",
                new Dictionary<string, string>
                {
                    ["type"] = "waitlist.slot-opened",
                    ["waitingListEntryId"] = entry.Id.ToString(),
                    ["doctorId"] = entry.DoctorId.ToString(),
                    ["date"] = date,
                },
                [doctorName, date]);
            await dispatcher.SendAsync(entry.Patient, entry.Doctor.ClinicId, content, pushEnabled: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to send the waiting-list notification for entry {EntryId}.", waitingListEntryId);
        }
    }

    private async Task SendAsync(Guid appointmentId, NotificationKind kind, CancellationToken ct)
    {
        try
        {
            var appointment = await db.Appointments.AsNoTracking()
                .Include(a => a.Slot!).ThenInclude(s => s.Doctor!).ThenInclude(d => d.Clinic)
                .Include(a => a.Patient)
                .FirstOrDefaultAsync(a => a.Id == appointmentId, ct);
            if (appointment is null)
            {
                return;
            }

            var patient = appointment.Patient!;
            var content = Compose(appointment, patient.PreferredLanguage, kind);

            // pushReminders gates the confirmation and reminder pushes; a clinic cancellation, and the clinic turning a
            // request down, are always pushed: the patient is waiting to hear about that booking.
            var pushEnabled = kind is NotificationKind.CancelledByClinic or NotificationKind.Declined or NotificationKind.ReviewPrompt
                || features.IsEnabled(FeatureKeys.PushReminders, appointment.Slot!.ClinicId);
            await dispatcher.SendAsync(patient, appointment.Slot!.ClinicId, content, pushEnabled, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to send {Kind} notification for appointment {AppointmentId}.", kind, appointmentId);
        }
    }

    private static OutboundContent Compose(Appointment appointment, string language, NotificationKind kind)
    {
        var english = language == "en";
        var slot = appointment.Slot!;
        var doctor = slot.Doctor!;
        var clinic = doctor.Clinic!;
        var zone = ClinicTime.FindZone(clinic.Timezone);
        var when = ClinicTime.ToLocal(slot.StartsAt, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var doctorName = english ? doctor.NameEn : doctor.NameAr;
        var clinicName = english ? clinic.NameEn : clinic.NameAr;
        var address = english ? clinic.AddressEn : clinic.AddressAr;
        var video = appointment.Mode == AppointmentMode.Video
            ? (english ? " (video consultation)" : " (استشارة فيديو)")
            : "";

        var (type, title, body) = kind switch
        {
            NotificationKind.Received => (
                "appointment.received",
                english ? "Booking received" : "استلمنا حجزك",
                (english
                    ? $"{doctorName} at {clinicName}, {when}. Waiting for the clinic to confirm."
                    : $"{doctorName} - {clinicName}، {when}. في انتظار تأكيد العيادة.") + video),
            NotificationKind.Confirmed => (
                "appointment.confirmed",
                english ? "Appointment confirmed" : "تم تأكيد حجزك",
                // Online payment is off for the whole platform, so an in-clinic visit says where the money goes. A video
                // consultation has no desk to pay at, so it carries no payment sentence.
                appointment.Mode == AppointmentMode.Video
                    ? (english ? $"{doctorName} at {clinicName}, {when}." : $"{doctorName} - {clinicName}، {when}.") + video
                    : (english ? $"{doctorName} at {clinicName}, {when}. Payment at the clinic." : $"{doctorName} - {clinicName}، {when}. الدفع في العيادة.")),
            NotificationKind.CancelledByClinic => (
                "appointment.cancelled",
                english ? "Appointment cancelled by the clinic" : "ألغت العيادة حجزك",
                (english ? $"{doctorName}, {when}." : $"{doctorName}، {when}.")
                    + (string.IsNullOrWhiteSpace(appointment.CancelReason) ? "" : (english ? $" Reason: {appointment.CancelReason}." : $" السبب: {appointment.CancelReason}."))
                    + (english ? " Tap to book another time." : " اضغط لحجز موعد آخر.")),
            NotificationKind.Declined => (
                "appointment.declined",
                english ? "The clinic did not accept the booking" : "لم تقبل العيادة الحجز",
                (english
                    ? $"{doctorName}, {when}. It was still waiting for the clinic to confirm, so no confirmed appointment was cancelled."
                    : $"{doctorName}، {when}. كان الحجز بانتظار تأكيد العيادة، لذلك لم يُلغَ أي موعد مؤكد.")
                    + (string.IsNullOrWhiteSpace(appointment.CancelReason) ? "" : (english ? $" Reason: {appointment.CancelReason}." : $" السبب: {appointment.CancelReason}."))
                    + (english ? " Tap to book another time." : " اضغط لحجز موعد آخر.")),
            NotificationKind.ReviewPrompt => (
                "review.prompt",
                english ? "Rate your visit" : "قيّم زيارتك",
                english ? $"How was your visit with {doctorName}? Tap to leave a rating." : $"كيف كانت زيارتك مع {doctorName}؟ اضغط لإضافة تقييمك."),
            _ => (
                "appointment.reminder",
                english ? "Appointment reminder" : "تذكير بموعدك",
                (english ? $"{doctorName} at {clinicName}, {when}. {address}" : $"{doctorName} - {clinicName}، {when}. {address}") + video),
        };

        return new OutboundContent(
            type,
            title,
            body,
            new Dictionary<string, string> { ["type"] = type, ["appointmentId"] = appointment.Id.ToString() },
            [doctorName, clinicName, when]);
    }

    private enum NotificationKind
    {
        Received,
        Confirmed,
        CancelledByClinic,
        Declined,
        Reminder,
        ReviewPrompt,
    }
}
