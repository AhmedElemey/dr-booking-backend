using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Notifications;

namespace Moonlight.Tests;

// WhatsApp goes first when it is allowed; SMS is the fallback and is never sent on top of a delivered WhatsApp message.
public class MessageFallbackTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private MoonlightApiFactory NewFactory(bool smsOn = true)
    {
        var factory = new MoonlightApiFactory(db.ConnectionString, settings: new() { ["Sms:NotificationsEnabled"] = smsOn ? "true" : "false" }) { RecordWhatsApp = true };
        var features = factory.Services.GetRequiredService<FeatureService>();
        var current = features.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        current[FeatureKeys.WhatsappReminders] = true;
        features.Apply(current, FeatureSources.Console, DateTime.UtcNow);
        return factory;
    }

    // The outbox of one patient in send order, e.g. "WhatsApp:Failed,Sms:Sent".
    private static async Task<string> OutboxAsync(TestWorld world, Guid userId) =>
        string.Join(",", (await world.WithDbAsync(d => d.OutboundMessages.AsNoTracking().Where(m => m.UserId == userId).OrderBy(m => m.CreatedAt).ToListAsync()))
            .Select(m => $"{m.Channel}:{m.Status}"));

    private static async Task BookAsync(TestWorld world, Session patient)
    {
        var doctor = await world.NewDoctorAsync(await world.NewClinicAsync());
        await world.BookAsync(patient, await world.NewSlotAsync(doctor, TimeSpan.FromDays(1)));
    }

    [Fact]
    public async Task Booking_message_goes_by_whatsapp_only_when_whatsapp_delivers()
    {
        await using var factory = NewFactory();
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();

        await BookAsync(world, patient);

        Assert.Single(factory.WhatsApp.Sent);
        Assert.Empty(factory.Sms.Sent);
        Assert.Equal("WhatsApp:Sent", await OutboxAsync(world, patient.User!.Id));
    }

    // The pending booking the clinic turns down has its own approved WhatsApp template: the cancelled one would read to
    // the patient as a cancelled appointment, which is exactly what a declined request was not (Ahmed, Dec 21, 2026).
    [Fact]
    public async Task A_pending_booking_turned_down_goes_by_the_declined_whatsapp_template()
    {
        await using var factory = NewFactory();
        var features = factory.Services.GetRequiredService<FeatureService>();
        var current = features.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        current[FeatureKeys.ManualReview] = true;
        features.Apply(current, FeatureSources.Console, DateTime.UtcNow);
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();
        var clinic = await world.NewClinicAsync();
        var doctor = await world.NewDoctorAsync(clinic);
        var booked = await world.BookAsync(patient, await world.NewSlotAsync(doctor, TimeSpan.FromDays(1)));
        var staff = await world.LoginAsync(await world.NewStaffAsync(clinic, isAdmin: true));

        var rejected = await staff.PostAsync($"/api/v1/dashboard/appointments/{booked}/reject", new { reason = "no capacity" });

        Assert.Equal(200, rejected.StatusCode);
        var last = factory.WhatsApp.Sent[^1];
        Assert.Equal("appointment_declined", last.Template);
        Assert.Equal(patient.User!.Phone, last.Phone);
        Assert.Equal("WhatsApp:Sent", (await OutboxAsync(world, patient.User.Id)).Split(',')[^1]);
    }

    [Fact]
    public async Task Booking_message_falls_back_to_sms_when_whatsapp_fails()
    {
        await using var factory = NewFactory();
        factory.WhatsApp.Fail = true;
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();

        await BookAsync(world, patient);

        Assert.Equal(patient.User!.Phone, Assert.Single(factory.Sms.Sent).Phone);
        Assert.Equal("WhatsApp:Failed,Sms:Sent", await OutboxAsync(world, patient.User.Id));
    }

    // D-10: with no WhatsApp provider configured, سجل الرسائل showed a Failed WhatsApp row beside the SMS
    // row that actually went out. Nothing is attempted now, so only the real delivery is in the outbox.
    [Fact]
    public async Task Booking_message_skips_whatsapp_when_no_provider_is_configured()
    {
        await using var factory = NewFactory();
        factory.WhatsApp.IsConfigured = false;
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();

        await BookAsync(world, patient);

        Assert.Empty(factory.WhatsApp.Sent);
        Assert.Equal(patient.User!.Phone, Assert.Single(factory.Sms.Sent).Phone);
        Assert.Equal("Sms:Sent", await OutboxAsync(world, patient.User.Id));
    }

    [Fact]
    public async Task Booking_message_goes_by_sms_when_the_patient_opted_out_of_whatsapp()
    {
        await using var factory = NewFactory();
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { whatsAppOptIn = false });

        await BookAsync(world, patient);

        Assert.Empty(factory.WhatsApp.Sent);
        Assert.Single(factory.Sms.Sent);
        Assert.Equal("Sms:Sent", await OutboxAsync(world, patient.User!.Id));
    }

    private static async Task<RecallDelivery> RecallAsync(MoonlightApiFactory factory, Session patient, Guid clinicId, RecallChannel channel)
    {
        using var scope = factory.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<MessageDispatcher>();
        var content = new OutboundContent("recall", "Title", "Body", new Dictionary<string, string>(), ["Body"]);
        return await dispatcher.SendRecallAsync(patient.User!, clinicId, content, channel, CancellationToken.None);
    }

    [Fact]
    public async Task Recall_auto_falls_back_to_sms_when_whatsapp_fails_and_records_the_channel_that_delivered()
    {
        await using var factory = NewFactory();
        factory.WhatsApp.Fail = true;
        var world = new TestWorld(factory);
        var clinic = await world.NewClinicAsync();
        var patient = await world.NewPatientAsync();

        var delivery = await RecallAsync(factory, patient, clinic.Id, RecallChannel.Auto);

        Assert.Equal(new RecallDelivery(DeliveryOutcome.Sent, RecallChannel.Sms), delivery);
        Assert.Single(factory.Sms.Sent);
        Assert.Equal("WhatsApp:Failed,Sms:Sent", await OutboxAsync(world, patient.User!.Id));
    }

    [Fact]
    public async Task Recall_auto_uses_whatsapp_alone_when_it_delivers()
    {
        await using var factory = NewFactory();
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();

        var delivery = await RecallAsync(factory, patient, (await world.NewClinicAsync()).Id, RecallChannel.Auto);

        Assert.Equal(new RecallDelivery(DeliveryOutcome.Sent, RecallChannel.WhatsApp), delivery);
        Assert.Empty(factory.Sms.Sent);
    }

    [Fact]
    public async Task Recall_set_to_whatsapp_never_falls_back()
    {
        await using var factory = NewFactory();
        factory.WhatsApp.Fail = true;
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();

        var delivery = await RecallAsync(factory, patient, (await world.NewClinicAsync()).Id, RecallChannel.WhatsApp);

        Assert.Equal(new RecallDelivery(DeliveryOutcome.Failed, RecallChannel.WhatsApp), delivery);
        Assert.Empty(factory.Sms.Sent);
    }

    [Fact]
    public async Task Recall_auto_reports_a_failure_when_whatsapp_fails_and_nothing_else_is_on()
    {
        await using var factory = NewFactory(smsOn: false);
        factory.WhatsApp.Fail = true;
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();

        var delivery = await RecallAsync(factory, patient, (await world.NewClinicAsync()).Id, RecallChannel.Auto);

        Assert.Equal(new RecallDelivery(DeliveryOutcome.Failed, RecallChannel.WhatsApp), delivery);
        Assert.Empty(factory.Sms.Sent);
    }

    private static async Task RegisterDeviceAsync(Session patient)
    {
        var response = await patient.PutAsync("/api/v1/me/device-tokens", new { token = "token-" + Guid.NewGuid(), platform = "android" });
        Assert.Equal(200, response.StatusCode);
    }

    // WhatsApp off, so Auto has only push and SMS to work with.
    private static void DisableWhatsApp(MoonlightApiFactory factory)
    {
        var features = factory.Services.GetRequiredService<FeatureService>();
        var current = features.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        current[FeatureKeys.WhatsappReminders] = false;
        features.Apply(current, FeatureSources.Console, DateTime.UtcNow);
    }

    [Fact]
    public async Task Recall_auto_falls_back_to_sms_when_the_push_fails()
    {
        await using var factory = NewFactory();
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();
        DisableWhatsApp(factory);
        await RegisterDeviceAsync(patient);
        factory.Push.ThrowOnSend = true;

        var delivery = await RecallAsync(factory, patient, (await world.NewClinicAsync()).Id, RecallChannel.Auto);

        Assert.Equal(new RecallDelivery(DeliveryOutcome.Sent, RecallChannel.Sms), delivery);
        Assert.Equal(patient.User!.Phone, Assert.Single(factory.Sms.Sent).Phone);
        Assert.Equal("Push:Failed,Sms:Sent", await OutboxAsync(world, patient.User.Id));
    }

    [Fact]
    public async Task Recall_set_to_push_never_falls_back_to_sms()
    {
        await using var factory = NewFactory();
        var world = new TestWorld(factory);
        var patient = await world.NewPatientAsync();
        DisableWhatsApp(factory);
        await RegisterDeviceAsync(patient);
        factory.Push.ThrowOnSend = true;

        var delivery = await RecallAsync(factory, patient, (await world.NewClinicAsync()).Id, RecallChannel.Push);

        Assert.Equal(new RecallDelivery(DeliveryOutcome.Failed, RecallChannel.Push), delivery);
        Assert.Empty(factory.Sms.Sent);
    }
}
