using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Fcm;
using Moonlight.Api.Infrastructure.Sms;
using Moonlight.Api.Infrastructure.WhatsApp;

namespace Moonlight.Api.Features.Notifications;

// A patient message, ready for any channel. Kind is a stable key (also the outbox kind and the WhatsApp template key);
// WhatsAppParameters are the body parameters of the approved WhatsApp template.
public sealed record OutboundContent(
    string Kind,
    string Title,
    string Body,
    IReadOnlyDictionary<string, string> Data,
    IReadOnlyList<string> WhatsAppParameters);

public enum DeliveryOutcome
{
    Sent,
    Failed,
    Skipped,
}

/// <summary>The outcome of a recall delivery and the channel actually used (Auto when nothing could be used).</summary>
public sealed record RecallDelivery(DeliveryOutcome Outcome, RecallChannel Channel);

// Delivers one message to a patient over push / SMS / WhatsApp and records every attempt in the outbox
// (outbound_messages). Never throws for a provider failure: the failure is the outbox row.
public sealed class MessageDispatcher(
    MoonlightDbContext db,
    DbContextOptions<MoonlightDbContext> dbOptions,
    IPushSender push,
    ISmsSender sms,
    IWhatsAppSender whatsApp,
    IOptions<SmsOptions> smsOptions,
    IOptions<WhatsAppOptions> whatsAppOptions,
    FeatureService features,
    TimeProvider clock,
    ILogger<MessageDispatcher> logger)
{
    // Message kind -> (key under WhatsApp:Templates, default template name).
    private static readonly Dictionary<string, (string Key, string Default)> Templates = new()
    {
        ["appointment.confirmed"] = ("confirmed", "appointment_confirmed"),
        ["appointment.cancelled"] = ("cancelled", "appointment_cancelled"),
        // A pending booking the clinic turned down: its own approved template, because the cancelled one reads as a
        // cancelled appointment. WhatsApp must not be switched on for a clinic until appointment_declined is approved at
        // the provider (or WhatsApp:Templates:declined points at another approved template) (Ahmed, Dec 21, 2026).
        ["appointment.declined"] = ("declined", "appointment_declined"),
        ["appointment.reminder"] = ("reminder", "appointment_reminder"),
        ["waitlist.slot-opened"] = ("waitlist", "waiting_list_slot_opened"),
        ["review.prompt"] = ("review", "review_prompt"),
        ["recall"] = ("recall", "recall"),
        ["payment.refunded"] = ("refund", "payment_refunded"),
    };

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Standard appointment delivery: push to every device. WhatsApp goes first when it is allowed; SMS (when it is on and
    /// the patient has no device) is the fallback and is sent only if WhatsApp failed or is not allowed, so nobody gets the same text twice.
    /// </summary>
    public async Task SendAsync(User patient, Guid? clinicId, OutboundContent content, bool pushEnabled, CancellationToken ct)
    {
        if (!patient.IsActive)
        {
            return;
        }

        var tokens = pushEnabled
            ? await db.DeviceTokens.Where(t => t.UserId == patient.Id).Select(t => t.FcmToken).ToListAsync(ct)
            : [];

        if (tokens.Count > 0)
        {
            await PushAsync(patient, clinicId, tokens, content, ct);
        }

        var whatsApp = WhatsAppAllowed(patient, clinicId)
            ? await WhatsAppAsync(patient, clinicId, content, ct)
            : DeliveryOutcome.Skipped;

        if (tokens.Count == 0
            && whatsApp != DeliveryOutcome.Sent
            && (smsOptions.Value.NotificationsEnabled || EnabledFor(FeatureKeys.SmsNotifications, clinicId)))
        {
            await SmsAsync(patient, clinicId, content, ct);
        }
    }

    /// <summary>Recall delivery honouring the campaign's channel. Skipped when the patient cannot be reached that way.</summary>
    public async Task<RecallDelivery> SendRecallAsync(User patient, Guid clinicId, OutboundContent content, RecallChannel channel, CancellationToken ct)
    {
        var whatsAppFailed = false;
        if (channel is RecallChannel.WhatsApp or RecallChannel.Auto && WhatsAppAllowed(patient, clinicId))
        {
            var outcome = await WhatsAppAsync(patient, clinicId, content, ct);

            // An explicit WhatsApp campaign stays WhatsApp only; Auto carries on with push and SMS when WhatsApp failed.
            if (outcome == DeliveryOutcome.Sent || channel == RecallChannel.WhatsApp)
            {
                return new RecallDelivery(outcome, RecallChannel.WhatsApp);
            }

            whatsAppFailed = true;
        }

        if (channel == RecallChannel.WhatsApp)
        {
            return new RecallDelivery(DeliveryOutcome.Skipped, channel);
        }

        var pushFailed = false;
        if (channel is RecallChannel.Push or RecallChannel.Auto)
        {
            var tokens = await db.DeviceTokens.Where(t => t.UserId == patient.Id).Select(t => t.FcmToken).ToListAsync(ct);
            if (tokens.Count > 0)
            {
                var outcome = await PushAsync(patient, clinicId, tokens, content, ct);

                // An explicit push campaign stops here; Auto still has SMS when the push did not go out.
                if (outcome == DeliveryOutcome.Sent || channel == RecallChannel.Push)
                {
                    return new RecallDelivery(outcome, RecallChannel.Push);
                }

                pushFailed = true;
            }
        }

        var smsAllowed = channel == RecallChannel.Sms
            || (channel == RecallChannel.Auto && (smsOptions.Value.NotificationsEnabled || EnabledFor(FeatureKeys.SmsNotifications, clinicId)));
        if (smsAllowed)
        {
            return new RecallDelivery(await SmsAsync(patient, clinicId, content, ct), RecallChannel.Sms);
        }

        if (pushFailed)
        {
            return new RecallDelivery(DeliveryOutcome.Failed, RecallChannel.Push);
        }

        // Nothing else could carry it: a failed WhatsApp attempt is a failure, not a skip.
        return whatsAppFailed
            ? new RecallDelivery(DeliveryOutcome.Failed, RecallChannel.WhatsApp)
            : new RecallDelivery(DeliveryOutcome.Skipped, channel);
    }

    // The switches are per clinic; a message without a clinic falls back to the deployment value.
    private bool EnabledFor(string key, Guid? clinicId) =>
        clinicId is { } id ? features.IsEnabled(key, id) : features.IsEnabled(key);

    // No provider configured: an attempt would fail every time and leave a Failed row beside the SMS
    // row that did go out, which reads in سجل الرسائل as a second message that was sent and failed.
    private bool WhatsAppAllowed(User patient, Guid? clinicId) =>
        whatsApp.IsConfigured && EnabledFor(FeatureKeys.WhatsappReminders, clinicId) && patient.WhatsAppOptIn;

    private async Task<DeliveryOutcome> PushAsync(User patient, Guid? clinicId, IReadOnlyList<string> tokens, OutboundContent content, CancellationToken ct)
    {
        var message = new PushMessage(content.Title, content.Body, content.Data);
        try
        {
            var invalid = await push.SendAsync(tokens, message, ct);
            if (invalid.Count > 0)
            {
                await db.DeviceTokens.Where(t => invalid.Contains(t.FcmToken)).ExecuteDeleteAsync(ct);
            }

            await LogAsync(MessageChannel.Push, Devices(tokens.Count, patient.PreferredLanguage), patient, clinicId, content, MessageStatus.Sent, null, null, ct);
            return DeliveryOutcome.Sent;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Push {Kind} to user {UserId} failed.", content.Kind, patient.Id);
            await LogAsync(MessageChannel.Push, Devices(tokens.Count, patient.PreferredLanguage), patient, clinicId, content, MessageStatus.Failed, null, ex.Message, ct);
            return DeliveryOutcome.Failed;
        }
    }

    /// <summary>
    /// What a push row says in the outbox's "to" column. The row is read next to the message it carried, which is in the
    /// patient's language, so the count is written in that language too rather than as "1 device(s)" in the middle of it.
    /// </summary>
    private static string Devices(int count, string? language) => language == "en"
        ? count == 1 ? "1 device" : $"{count} devices"
        : count switch
        {
            1 => "جهاز واحد",
            2 => "جهازان",
            _ => $"{count} أجهزة",
        };

    private async Task<DeliveryOutcome> SmsAsync(User patient, Guid? clinicId, OutboundContent content, CancellationToken ct)
    {
        try
        {
            await sms.SendAsync(patient.Phone, $"{content.Title}: {content.Body}", ct);
            await LogAsync(MessageChannel.Sms, patient.Phone, patient, clinicId, content, MessageStatus.Sent, null, null, ct);
            return DeliveryOutcome.Sent;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "SMS {Kind} to user {UserId} failed.", content.Kind, patient.Id);
            await LogAsync(MessageChannel.Sms, patient.Phone, patient, clinicId, content, MessageStatus.Failed, null, ex.Message, ct);
            return DeliveryOutcome.Failed;
        }
    }

    private async Task<DeliveryOutcome> WhatsAppAsync(User patient, Guid? clinicId, OutboundContent content, CancellationToken ct)
    {
        var (key, fallback) = Templates.GetValueOrDefault(content.Kind, (content.Kind, content.Kind.Replace('.', '_').Replace('-', '_')));
        var template = whatsAppOptions.Value.Templates.TryGetValue(key, out var configured) && !string.IsNullOrWhiteSpace(configured) ? configured : fallback;
        try
        {
            var result = await whatsApp.SendAsync(patient.Phone, template, patient.PreferredLanguage, content.WhatsAppParameters, ct);
            await LogAsync(MessageChannel.WhatsApp, patient.Phone, patient, clinicId, content, MessageStatus.Sent, result.ProviderRef, null, ct);
            return DeliveryOutcome.Sent;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "WhatsApp {Kind} to user {UserId} failed.", content.Kind, patient.Id);
            await LogAsync(MessageChannel.WhatsApp, patient.Phone, patient, clinicId, content, MessageStatus.Failed, null, ex.Message, ct);
            return DeliveryOutcome.Failed;
        }
    }

    private async Task LogAsync(
        MessageChannel channel, string to, User patient, Guid? clinicId, OutboundContent content,
        MessageStatus status, string? providerRef, string? error, CancellationToken ct)
    {
        try
        {
            // A context of its own: the write never flushes (or inherits the failure of) the caller's pending changes.
            await using var outbox = new MoonlightDbContext(dbOptions);
            outbox.OutboundMessages.Add(new OutboundMessage
            {
                Channel = channel,
                To = to,
                UserId = patient.Id,
                ClinicId = clinicId,
                Kind = content.Kind,
                Body = Truncate($"{content.Title}: {content.Body}", 4000),
                Status = status,
                ProviderRef = providerRef,
                Error = error is null ? null : Truncate(error, 1000),
                CreatedAt = Now,
            });
            await outbox.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not write the outbox row for {Kind}.", content.Kind);
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
