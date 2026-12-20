namespace jomav4_api.Services;

public interface IOtpDelivery
{
    bool IsConfigured { get; }
    Task SendAsync(string phoneNumber, string code, CancellationToken cancellationToken);
}

public sealed class DevelopmentOtpDelivery : IOtpDelivery
{
    public bool IsConfigured => true;

    public Task SendAsync(string phoneNumber, string code, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

public sealed class UnconfiguredOtpDelivery : IOtpDelivery
{
    public bool IsConfigured => false;

    public Task SendAsync(string phoneNumber, string code, CancellationToken cancellationToken) =>
        throw new OtpDeliveryNotConfiguredException(
            "Configure a production SMS delivery provider before enabling production OTP login.");
}

public sealed class OtpDeliveryNotConfiguredException(string message) : Exception(message);
