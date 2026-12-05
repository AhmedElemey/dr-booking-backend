using FirebaseAdmin;
using FirebaseAdmin.Messaging;

using Google.Apis.Auth.OAuth2;

namespace Moonlight.Api.Infrastructure.Fcm;

public sealed class FcmPushSender : IPushSender
{
    private readonly FirebaseMessaging _messaging;
    private readonly ILogger<FcmPushSender> _logger;

    public FcmPushSender(string serviceAccountJson, ILogger<FcmPushSender> logger)
    {
        _logger = logger;
        var app = FirebaseApp.GetInstance("moonlight") ?? FirebaseApp.Create(
            new AppOptions { Credential = GoogleCredential.FromJson(serviceAccountJson) },
            "moonlight");
        _messaging = FirebaseMessaging.GetMessaging(app);
    }

    public async Task<IReadOnlyList<string>> SendAsync(IReadOnlyList<string> tokens, PushMessage message, CancellationToken ct = default)
    {
        var invalid = new List<string>();
        foreach (var token in tokens)
        {
            try
            {
                var name = await _messaging.SendAsync(
                    new Message
                    {
                        Token = token,
                        Notification = new Notification { Title = message.Title, Body = message.Body },
                        Data = message.Data.ToDictionary(kv => kv.Key, kv => kv.Value),
                    },
                    ct);

                // The name Firebase answers with is the message id: it is what support asks for when a push is said not to
                // have arrived. The token itself is never logged, only its last characters.
                _logger.LogInformation(
                    "FCM message {MessageId} sent to the device ending {TokenSuffix}.",
                    name,
                    token.Length > 6 ? token[^6..] : token);
            }
            catch (FirebaseMessagingException ex) when (ex.MessagingErrorCode is MessagingErrorCode.Unregistered or MessagingErrorCode.InvalidArgument)
            {
                _logger.LogInformation("FCM token rejected ({Code}); it will be removed.", ex.MessagingErrorCode);
                invalid.Add(token);
            }
        }

        return invalid;
    }
}
