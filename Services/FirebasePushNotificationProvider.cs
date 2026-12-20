using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;

namespace jomav4_api.Services;

public sealed class FirebasePushNotificationProvider : IPushNotificationProvider
{
    private readonly Lock _initLock = new();
    private readonly string? _credentialPath;
    private readonly string? _credentialJson;
    private FirebaseApp? _app;
    private bool _initialized;

    public FirebasePushNotificationProvider(IConfiguration configuration)
    {
        _credentialPath =
            configuration["Firebase:ServiceAccountPath"] ??
            configuration["Firebase__ServiceAccountPath"] ??
            configuration["GOOGLE_APPLICATION_CREDENTIALS"] ??
            configuration["FIREBASE_SERVICE_ACCOUNT_PATH"];
        _credentialJson =
            configuration["Firebase:ServiceAccountJson"] ??
            configuration["Firebase__ServiceAccountJson"] ??
            configuration["FIREBASE_SERVICE_ACCOUNT_JSON"];
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_credentialPath) ||
        !string.IsNullOrWhiteSpace(_credentialJson);

    public async Task SendAsync(string token, string title, string body, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException("A push token is required.", nameof(token));
        }

        var app = GetOrCreateApp()
            ?? throw new PushNotificationNotConfiguredException(
                "FCM sending is not configured. Set Firebase__ServiceAccountPath or GOOGLE_APPLICATION_CREDENTIALS to a Firebase service account JSON file.");

        var message = new Message
        {
#pragma warning disable CS0618 // Standard FCM registration tokens from getToken() require Token rather than Fid.
            Token = token,
#pragma warning restore CS0618
            Notification = new Notification
            {
                Title = title,
                Body = body
            }
        };

        await FirebaseMessaging.GetMessaging(app).SendAsync(message, cancellationToken);
    }

    private FirebaseApp? GetOrCreateApp()
    {
        if (_initialized)
        {
            return _app;
        }

        lock (_initLock)
        {
            if (_initialized)
            {
                return _app;
            }

            _initialized = true;
            if (!IsConfigured)
            {
                return null;
            }

            try
            {
                GoogleCredential credential;
                if (!string.IsNullOrWhiteSpace(_credentialJson))
                {
                    credential = CredentialFactory.FromJson(
                        _credentialJson,
                        JsonCredentialParameters.ServiceAccountCredentialType);
                }
                else
                {
                    var path = _credentialPath!.Trim();
                    if (!File.Exists(path))
                    {
                        throw new FileNotFoundException(
                            $"Firebase service account file was not found at '{path}'.",
                            path);
                    }

                    credential = CredentialFactory.FromFile(
                        path,
                        JsonCredentialParameters.ServiceAccountCredentialType);
                }

                _app = FirebaseApp.Create(
                    new AppOptions
                    {
                        Credential = credential
                    },
                    $"jomav4-api-{Guid.NewGuid():N}");
            }
            catch
            {
                _initialized = false;
                throw;
            }

            return _app;
        }
    }
}

public sealed class PushNotificationNotConfiguredException(string message) : Exception(message);
