using System.Security.Cryptography;
using System.Text;
using jomav4_api.Configuration;

namespace jomav4_api.Services;

public sealed class OtpService(
    RedisStateStore stateStore,
    AuthOptions options,
    IOtpDelivery delivery)
{
    private readonly byte[] _hashKey = Encoding.UTF8.GetBytes(options.OtpHashKey);

    public int OtpLifetimeSeconds => options.OtpLifetimeSeconds;

    public async Task RequestOtpAsync(string phoneNumber, CancellationToken cancellationToken)
    {
        await RequestOtpCoreAsync(phoneNumber, cancellationToken);
    }

    public async Task RequestSignupOtpAsync(
        string phoneNumber,
        string username,
        CancellationToken cancellationToken)
    {
        var lifetime = TimeSpan.FromSeconds(options.OtpLifetimeSeconds);
        await stateStore.SaveSignupIntentAsync(phoneNumber, username, lifetime, cancellationToken);
        await RequestOtpCoreAsync(
            phoneNumber,
            cancellationToken,
            async hash =>
            {
                await stateStore.DeleteOtpIfMatchesAsync(phoneNumber, hash, cancellationToken);
                await stateStore.DeleteSignupIntentAsync(phoneNumber, cancellationToken);
            });
    }

    private async Task RequestOtpCoreAsync(
        string phoneNumber,
        CancellationToken cancellationToken,
        Func<string, Task>? cleanup = null)
    {
        if (!delivery.IsConfigured)
        {
            throw new OtpDeliveryNotConfiguredException(
                "Configure a production SMS delivery provider before enabling production OTP login.");
        }

        var code = options.IsDevelopmentMode
            ? "123456"
            : RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var hash = HashOtp(phoneNumber, code);
        await stateStore.SaveOtpAsync(
            phoneNumber,
            hash,
            TimeSpan.FromSeconds(options.OtpLifetimeSeconds),
            cancellationToken);

        try
        {
            await delivery.SendAsync(phoneNumber, code, cancellationToken);
        }
        catch
        {
            await stateStore.DeleteOtpIfMatchesAsync(phoneNumber, hash, cancellationToken);
            if (cleanup is not null)
            {
                await cleanup(hash);
            }

            throw;
        }
    }

    public async Task<bool> ConsumeOtpAsync(string phoneNumber, string code, CancellationToken cancellationToken)
    {
        var otpHash = HashOtp(phoneNumber, code);
        return await stateStore.TryConsumeOtpAsync(phoneNumber, otpHash, cancellationToken);
    }

    public async Task<SessionResponse> CreateSessionAsync(
        string phoneNumber,
        string? username,
        CancellationToken cancellationToken)
    {
        var token = CreateUrlSafeSecret(32);
        var signingKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var expiresAt = DateTimeOffset.UtcNow.AddDays(options.SessionLifetimeDays);
        var session = new SessionData(phoneNumber, signingKey, expiresAt, username);
        await stateStore.SaveSessionAsync(token, session, cancellationToken);

        return new SessionResponse(token, signingKey, expiresAt);
    }

    public async Task<SessionResponse?> VerifyOtpAsync(
        string phoneNumber,
        string code,
        string? username,
        CancellationToken cancellationToken)
    {
        if (!await ConsumeOtpAsync(phoneNumber, code, cancellationToken))
        {
            return null;
        }

        return await CreateSessionAsync(phoneNumber, username, cancellationToken);
    }

    private string HashOtp(string phoneNumber, string code)
    {
        var payload = Encoding.UTF8.GetBytes($"{phoneNumber}\n{code}");
        return Convert.ToHexString(HMACSHA256.HashData(_hashKey, payload));
    }

    private static string CreateUrlSafeSecret(int byteLength) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteLength))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}

public sealed record SessionResponse(string SessionToken, string SigningKey, DateTimeOffset ExpiresAt);
