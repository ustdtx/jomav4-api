using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;

namespace jomav4_api.Services;

public sealed class RedisStateStore(IConnectionMultiplexer redis)
{
    private const string SaveOtpScript = """
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])
        redis.call('DEL', KEYS[2])
        return 1
        """;
    private const string ConsumeOtpScript = """
        local current = redis.call('GET', KEYS[1])
        if not current then
            return 0
        end
        if current == ARGV[1] then
            redis.call('DEL', KEYS[1], KEYS[2])
            return 1
        end
        local attempts = redis.call('INCR', KEYS[2])
        local ttl = redis.call('TTL', KEYS[1])
        if ttl > 0 then
            redis.call('EXPIRE', KEYS[2], ttl)
        end
        if attempts >= tonumber(ARGV[2]) then
            redis.call('DEL', KEYS[1], KEYS[2])
        end
        return 0
        """;
    private const string DeleteOtpIfMatchesScript = """
        local current = redis.call('GET', KEYS[1])
        if current == ARGV[1] then
            return redis.call('DEL', KEYS[1], KEYS[2])
        end
        return 0
        """;

    private readonly IDatabase _database = redis.GetDatabase();

    public async Task SaveOtpAsync(
        string phoneNumber,
        string otpHash,
        TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lifetimeMilliseconds = (long)Math.Ceiling(lifetime.TotalMilliseconds);
        await _database.ScriptEvaluateAsync(
            SaveOtpScript,
            [OtpKey(phoneNumber), OtpAttemptsKey(phoneNumber)],
            [otpHash, lifetimeMilliseconds]);
    }

    public async Task<bool> TryConsumeOtpAsync(
        string phoneNumber,
        string otpHash,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _database.ScriptEvaluateAsync(
            ConsumeOtpScript,
            [OtpKey(phoneNumber), OtpAttemptsKey(phoneNumber)],
            [otpHash, 5]);
        return (long)result == 1;
    }

    public async Task DeleteOtpIfMatchesAsync(
        string phoneNumber,
        string otpHash,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _database.ScriptEvaluateAsync(
            DeleteOtpIfMatchesScript,
            [OtpKey(phoneNumber), OtpAttemptsKey(phoneNumber)],
            [otpHash]);
    }

    public async Task SaveSessionAsync(
        string sessionToken,
        SessionData session,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ttl = session.ExpiresAt - DateTimeOffset.UtcNow;
        await _database.StringSetAsync(SessionKey(HashToken(sessionToken)), JsonSerializer.Serialize(session), ttl);
    }

    public async Task<AuthenticatedSession?> FindSessionAsync(
        string sessionToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sessionId = HashToken(sessionToken);
        var value = await _database.StringGetAsync(SessionKey(sessionId));
        if (value.IsNullOrEmpty)
        {
            return null;
        }

        var session = JsonSerializer.Deserialize<SessionData>(value.ToString());
        if (session is null || session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return null;
        }

        return new AuthenticatedSession(sessionId, session.PhoneNumber, session.SigningKey, session.ExpiresAt, session.Username);
    }

    public Task<bool> TryRegisterNonceAsync(
        string sessionId,
        string nonce,
        TimeSpan lifetime,
        CancellationToken cancellationToken) =>
        _database.StringSetAsync(
            $"request-nonce:{sessionId}:{nonce}",
            "1",
            lifetime,
            When.NotExists);

    public Task<bool> DeleteSessionAsync(string sessionId) =>
        _database.KeyDeleteAsync(SessionKey(sessionId));

    public async Task SavePushTokenAsync(
        string sessionId,
        string platform,
        string token,
        DateTimeOffset expiresAt)
    {
        var ttl = expiresAt - DateTimeOffset.UtcNow;
        var value = JsonSerializer.Serialize(new PushDevice(platform, token));
        await _database.StringSetAsync(PushDeviceKey(sessionId), value, ttl);
        await _database.SetAddAsync(PushDeviceIndexKey, sessionId);
    }

    public Task SaveSignupIntentAsync(
        string phoneNumber,
        string username,
        TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _database.StringSetAsync(SignupIntentKey(phoneNumber), username, lifetime);
    }

    public async Task<string?> GetSignupIntentAsync(string phoneNumber, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = await _database.StringGetAsync(SignupIntentKey(phoneNumber));
        return value.IsNullOrEmpty ? null : value.ToString();
    }

    public Task DeleteSignupIntentAsync(string phoneNumber, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _database.KeyDeleteAsync(SignupIntentKey(phoneNumber));
    }

    public async Task<IReadOnlyList<PushDevice>> GetPushDevicesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sessionIds = await _database.SetMembersAsync(PushDeviceIndexKey);
        var devices = new List<PushDevice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var sessionId in sessionIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = await _database.StringGetAsync(PushDeviceKey(sessionId.ToString()));
            if (value.IsNullOrEmpty)
            {
                await _database.SetRemoveAsync(PushDeviceIndexKey, sessionId);
                continue;
            }

            PushDevice? device;
            try
            {
                device = JsonSerializer.Deserialize<PushDevice>(value.ToString());
            }
            catch (JsonException)
            {
                continue;
            }

            if (device is not null &&
                !string.IsNullOrWhiteSpace(device.Token) &&
                seen.Add($"{device.Platform}:{device.Token}"))
            {
                devices.Add(device);
            }
        }

        return devices;
    }

    private const string PushDeviceIndexKey = "push-devices";

    private static string OtpKey(string phoneNumber) => $"auth:otp:{phoneNumber}";
    private static string OtpAttemptsKey(string phoneNumber) => $"auth:otp-attempts:{phoneNumber}";
    private static string SessionKey(string sessionId) => $"auth:session:{sessionId}";
    private static string PushDeviceKey(string sessionId) => $"push-device:{sessionId}";
    private static string SignupIntentKey(string phoneNumber) => $"auth:signup-intent:{phoneNumber}";

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

public sealed record SessionData(string PhoneNumber, string SigningKey, DateTimeOffset ExpiresAt, string? Username = null);
public sealed record AuthenticatedSession(
    string SessionId,
    string PhoneNumber,
    string SigningKey,
    DateTimeOffset ExpiresAt,
    string? Username = null);
public sealed record PushDevice(string Platform, string Token);
