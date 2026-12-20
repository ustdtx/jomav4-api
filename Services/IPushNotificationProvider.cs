namespace jomav4_api.Services;

public interface IPushNotificationProvider
{
    bool IsConfigured { get; }
    Task SendAsync(string token, string title, string body, CancellationToken cancellationToken);
}

public sealed class UnconfiguredFcmNotificationProvider : IPushNotificationProvider
{
    public bool IsConfigured => false;

    public Task SendAsync(string token, string title, string body, CancellationToken cancellationToken) =>
        throw new PushNotificationNotConfiguredException(
            "FCM sending is not configured. Register an FCM-backed IPushNotificationProvider before sending notifications.");
}
