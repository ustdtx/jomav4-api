using System.Diagnostics;
using System.Text.RegularExpressions;
using jomav4_api.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using StackExchange.Redis;

namespace jomav4_api.Services;

public sealed class HealthService(
    IConnectionMultiplexer redis,
    IMongoClient mongoClient,
    MongoOptions mongoOptions,
    CdnStorageService cdn,
    ILogger<HealthService> logger)
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(4);

    public async Task<HealthCheckResult> CheckRedisAsync(CancellationToken cancellationToken)
    {
        return await RunCheckAsync(
            async () =>
            {
                await redis.GetDatabase().PingAsync();
                return "PING ok";
            },
            cancellationToken);
    }

    public async Task<HealthCheckResult> CheckMongoAsync(CancellationToken cancellationToken)
    {
        return await RunCheckAsync(
            async () =>
            {
                await mongoClient
                    .GetDatabase("admin")
                    .RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: cancellationToken);
                return $"ping ok (database: {mongoOptions.DatabaseName})";
            },
            cancellationToken);
    }

    public async Task<HealthCheckResult> CheckCdnAsync(CancellationToken cancellationToken)
    {
        return await RunCheckAsync(
            async () => await cdn.CheckHealthAsync(cancellationToken),
            cancellationToken);
    }

    private async Task<HealthCheckResult> RunCheckAsync(
        Func<Task<string>> check,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var detail = await check().WaitAsync(CheckTimeout, cancellationToken);
            return new HealthCheckResult("ok", stopwatch.ElapsedMilliseconds, detail);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Health check failed");
            return new HealthCheckResult("down", stopwatch.ElapsedMilliseconds, Sanitize(exception));
        }
    }

    private static string Sanitize(Exception exception)
    {
        var messages = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            var message = current.Message?.Trim();
            if (!string.IsNullOrWhiteSpace(message) && !messages.Contains(message, StringComparer.Ordinal))
            {
                messages.Add(message);
            }
        }

        var combined = messages.Count == 0 ? "Unknown error" : string.Join(" | ", messages);
        var sanitized = Regex.Replace(combined, @"://[^@\s]+@", "://***@");
        sanitized = Regex.Replace(sanitized, @"(?i)(password|pwd)=([^,;\s]+)", "$1=***");
        return sanitized.Length > 400 ? sanitized[..400] : sanitized;
    }
}

public sealed record HealthCheckResult(string Status, long LatencyMs, string? Detail);
