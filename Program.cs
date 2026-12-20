using System.Text;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using jomav4_api.Configuration;
using jomav4_api.Middleware;
using jomav4_api.Services;
using Microsoft.AspNetCore.RateLimiting;
using MongoDB.Driver;
using StackExchange.Redis;

LoadDotEnv(Path.Combine(Directory.GetCurrentDirectory(), ".env"));

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1_048_576);

string? ConfigValue(string flatKey, string sectionKey) =>
    builder.Configuration[flatKey] ?? builder.Configuration[sectionKey];

var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>()
    ?? throw new InvalidOperationException("Auth configuration is required.");
if (authOptions.Mode is not ("Development" or "Production"))
{
    throw new InvalidOperationException("Auth:Mode must be Development or Production.");
}

if (!authOptions.IsDevelopmentMode && Encoding.UTF8.GetByteCount(authOptions.OtpHashKey) < 32)
{
    throw new InvalidOperationException("Production requires Auth:OtpHashKey to contain at least 32 bytes.");
}

if (authOptions.OtpLifetimeSeconds <= 0 || authOptions.SessionLifetimeDays <= 0)
{
    throw new InvalidOperationException("OTP and session lifetimes must be positive.");
}

var versionOptions = builder.Configuration.GetSection(AppVersionOptions.SectionName).Get<AppVersionOptions>()
    ?? throw new InvalidOperationException("AppVersion configuration is required.");
if (!Version.TryParse(versionOptions.MinimumSupportedVersion, out _) ||
    !Version.TryParse(versionOptions.LatestVersion, out _))
{
    throw new InvalidOperationException("AppVersion versions must use a numeric format such as 1.2.3.");
}

var mongoOptions = new MongoOptions
{
    ConnectionString = ConfigValue("Mongo__ConnectionString", "Mongo:ConnectionString")
        ?? ConfigValue("MONGODB_URI", "Mongo:Uri")
        ?? ConfigValue("MONGO_URI", "Mongo:Uri")
        ?? string.Empty,
    DatabaseName = ConfigValue("Mongo__DatabaseName", "Mongo:DatabaseName")
        ?? ConfigValue("MONGODB_DB", "Mongo:DatabaseName")
        ?? "jomaV4"
};
if (string.IsNullOrWhiteSpace(mongoOptions.ConnectionString))
{
    throw new InvalidOperationException("Mongo:ConnectionString (or MONGODB_URI) is required.");
}

var cdnOptions = new CdnOptions
{
    BucketName = ConfigValue("S3_BUCKET", "S3:BucketName") ?? string.Empty,
    Region = ConfigValue("S3_REGION", "S3:Region") ?? "auto",
    EndpointUrl = ConfigValue("S3_ENDPOINT_URL", "S3:EndpointUrl") ?? string.Empty,
    PublicUrl = ConfigValue("S3_PUBLIC_URL", "S3:PublicUrl") ?? string.Empty,
    AccessKeyId = ConfigValue("S3_ACCESS_KEY_ID", "S3:AccessKeyId") ?? string.Empty,
    SecretAccessKey = ConfigValue("S3_SECRET_ACCESS_KEY", "S3:SecretAccessKey") ?? string.Empty
};

builder.Services.AddSingleton(authOptions);
builder.Services.AddSingleton(versionOptions);
builder.Services.AddSingleton(mongoOptions);
builder.Services.AddSingleton(cdnOptions);
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var connectionString = builder.Configuration["Redis:ConnectionString"]
        ?? throw new InvalidOperationException("Redis:ConnectionString is required.");
    return ConnectionMultiplexer.Connect(connectionString);
});
builder.Services.AddSingleton<IMongoClient>(_ =>
{
    var settings = MongoClientSettings.FromConnectionString(mongoOptions.ConnectionString);
    settings.ServerSelectionTimeout = TimeSpan.FromSeconds(4);
    settings.ConnectTimeout = TimeSpan.FromSeconds(4);
    return new MongoClient(settings);
});
builder.Services.AddSingleton(sp => sp.GetRequiredService<IMongoClient>().GetDatabase(mongoOptions.DatabaseName));
builder.Services.AddSingleton<RedisStateStore>();
builder.Services.AddSingleton<OtpService>();
builder.Services.AddSingleton<MongoUserService>();
builder.Services.AddSingleton<CdnStorageService>();
builder.Services.AddSingleton<HealthService>();
builder.Services.AddSingleton<IOtpDelivery>(
    authOptions.IsDevelopmentMode
        ? new DevelopmentOtpDelivery()
        : new UnconfiguredOtpDelivery());
builder.Services.AddSingleton<IPushNotificationProvider, FirebasePushNotificationProvider>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("otp-request", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("otp-verify", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    if (authOptions.IsDevelopmentMode)
    {
        policy.SetIsOriginAllowed(origin =>
                Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
                (uri.Host == "localhost" || uri.Host == "127.0.0.1" ||
                 System.Net.IPAddress.TryParse(uri.Host, out _)))
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders(
                HmacSigningMiddleware.ResponseSignatureHeader,
                AppVersionMiddleware.MinimumVersionHeader);
        return;
    }

    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    if (origins.Length == 0)
    {
        throw new InvalidOperationException("Production requires one or more Cors:AllowedOrigins.");
    }

    policy.WithOrigins(origins)
        .AllowAnyHeader()
        .AllowAnyMethod()
        .WithExposedHeaders(
            HmacSigningMiddleware.ResponseSignatureHeader,
            AppVersionMiddleware.MinimumVersionHeader);
}));

var app = builder.Build();

app.UseCors();
app.UseRateLimiter();
app.UseMiddleware<HmacSigningMiddleware>();
app.UseMiddleware<AppVersionMiddleware>();

app.MapGet("/api/v1/health", async (HealthService healthService, CancellationToken cancellationToken) =>
{
    var redisTask = healthService.CheckRedisAsync(cancellationToken);
    var mongoTask = healthService.CheckMongoAsync(cancellationToken);
    var cdnTask = healthService.CheckCdnAsync(cancellationToken);
    await Task.WhenAll(redisTask, mongoTask, cdnTask);

    var redis = await redisTask;
    var mongo = await mongoTask;
    var cdn = await cdnTask;
    var overall = new[] { redis, mongo, cdn }.All(check => check.Status == "ok")
        ? "ok"
        : "degraded";

    return Results.Ok(new
    {
        status = overall,
        service = "jomav4-api",
        checks = new
        {
            api = new { status = "ok", latencyMs = 0L, detail = "API responding" },
            redis = new { status = redis.Status, latencyMs = redis.LatencyMs, detail = redis.Detail },
            mongo = new { status = mongo.Status, latencyMs = mongo.LatencyMs, detail = mongo.Detail },
            cdn = new { status = cdn.Status, latencyMs = cdn.LatencyMs, detail = cdn.Detail }
        },
        timestamp = DateTimeOffset.UtcNow
    });
});

app.MapGet("/api/v1/app-version", (HttpContext context, AppVersionOptions options) =>
{
    var isAndroid = string.Equals(
        context.Request.Headers["X-Client-Platform"].ToString(),
        "android",
        StringComparison.OrdinalIgnoreCase);
    var updateUrl = isAndroid && !string.IsNullOrWhiteSpace(options.AndroidUpdateUrl)
        ? options.AndroidUpdateUrl
        : options.UpdateUrl;

    return Results.Ok(new AppVersionResponse(
        options.MinimumSupportedVersion,
        options.LatestVersion,
        updateUrl));
});

app.MapPost("/api/v1/auth/signup", async (
    SignupRequest request,
    MongoUserService users,
    OtpService otpService,
    CancellationToken cancellationToken) =>
{
    var username = request.Username?.Trim() ?? string.Empty;
    if (!Regex.IsMatch(username, "^[A-Za-z0-9_]{3,32}$") ||
        !PhoneNumber.TryNormalize(request.PhoneNumber, out var phoneNumber))
    {
        return Results.BadRequest(new
        {
            error = "A username (3-32 letters, numbers, or underscores) and an E.164 phone number are required."
        });
    }

    try
    {
        if (await users.ExistsByPhoneAsync(phoneNumber, cancellationToken))
        {
            return Results.Conflict(new
            {
                error = "An account with this phone number already exists. Log in with your phone number."
            });
        }

        if (await users.ExistsByUsernameAsync(username, cancellationToken))
        {
            return Results.Conflict(new { error = "That username is already taken." });
        }

        await otpService.RequestSignupOtpAsync(phoneNumber, username, cancellationToken);
        return Results.Accepted(value: new { expiresInSeconds = otpService.OtpLifetimeSeconds });
    }
    catch (OtpDeliveryNotConfiguredException exception)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "OTP delivery is not configured.",
            detail: exception.Message);
    }
    catch (Exception exception) when (exception is MongoException or TimeoutException)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Account database is unavailable.");
    }
})
.RequireRateLimiting("otp-request");

app.MapPost("/api/v1/auth/signup/verify", async (
    VerifyOtpRequest request,
    MongoUserService users,
    OtpService otpService,
    RedisStateStore stateStore,
    CancellationToken cancellationToken) =>
{
    if (!PhoneNumber.TryNormalize(request.PhoneNumber, out var phoneNumber) ||
        !IsValidOtpCode(request.Code))
    {
        return Results.BadRequest(new { error = "A valid phone number and six-digit code are required." });
    }

    try
    {
        var consumed = await otpService.ConsumeOtpAsync(phoneNumber, request.Code!, cancellationToken);
        if (!consumed)
        {
            return Results.Json(
                new { error = "The code is invalid, expired, or already used." },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var pendingUsername = await stateStore.GetSignupIntentAsync(phoneNumber, cancellationToken);
        if (string.IsNullOrWhiteSpace(pendingUsername))
        {
            return Results.BadRequest(new
            {
                error = "Signup expired or was not started. Request a new code."
            });
        }

        var user = await users.CreateAsync(pendingUsername, phoneNumber, cancellationToken);
        await stateStore.DeleteSignupIntentAsync(phoneNumber, cancellationToken);
        var session = await otpService.CreateSessionAsync(phoneNumber, user.Username, cancellationToken);
        return Results.Ok(session);
    }
    catch (UserConflictException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
    catch (Exception exception) when (exception is MongoException or TimeoutException)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Account database is unavailable.");
    }
})
.RequireRateLimiting("otp-verify");

app.MapPost("/api/v1/auth/otp", async (
    RequestOtpRequest request,
    MongoUserService users,
    OtpService otpService,
    CancellationToken cancellationToken) =>
{
    if (!PhoneNumber.TryNormalize(request.PhoneNumber, out var phoneNumber))
    {
        return Results.BadRequest(new { error = "A phone number in E.164 format is required." });
    }

    try
    {
        if (!await users.ExistsByPhoneAsync(phoneNumber, cancellationToken))
        {
            return Results.NotFound(new
            {
                error = "No account found for this phone number. Please sign up first."
            });
        }

        await otpService.RequestOtpAsync(phoneNumber, cancellationToken);
        return Results.Accepted(value: new { expiresInSeconds = otpService.OtpLifetimeSeconds });
    }
    catch (OtpDeliveryNotConfiguredException exception)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "OTP delivery is not configured.",
            detail: exception.Message);
    }
    catch (Exception exception) when (exception is MongoException or TimeoutException)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Account database is unavailable.");
    }
})
.RequireRateLimiting("otp-request");

app.MapPost("/api/v1/auth/verify", async (
    VerifyOtpRequest request,
    MongoUserService users,
    OtpService otpService,
    CancellationToken cancellationToken) =>
{
    if (!PhoneNumber.TryNormalize(request.PhoneNumber, out var phoneNumber) ||
        !IsValidOtpCode(request.Code))
    {
        return Results.BadRequest(new { error = "A valid phone number and six-digit code are required." });
    }

    try
    {
        var user = await users.FindByPhoneAsync(phoneNumber, cancellationToken);
        if (user is null)
        {
            return Results.NotFound(new
            {
                error = "No account found for this phone number. Please sign up first."
            });
        }

        var session = await otpService.VerifyOtpAsync(phoneNumber, request.Code!, user.Username, cancellationToken);
        return session is null
            ? Results.Json(
                new { error = "The code is invalid, expired, or already used." },
                statusCode: StatusCodes.Status401Unauthorized)
            : Results.Ok(session);
    }
    catch (Exception exception) when (exception is MongoException or TimeoutException)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Account database is unavailable.");
    }
})
.RequireRateLimiting("otp-verify");

app.MapGet("/api/v1/me", (HttpContext context) =>
{
    var session = HmacSigningMiddleware.GetSession(context);
    return Results.Ok(new
    {
        username = session.Username,
        phoneNumber = session.PhoneNumber,
        expiresAt = session.ExpiresAt
    });
});

app.MapPost("/api/v1/auth/logout", async (HttpContext context, RedisStateStore stateStore) =>
{
    var session = HmacSigningMiddleware.GetSession(context);
    await stateStore.DeleteSessionAsync(session.SessionId);
    return Results.NoContent();
});

app.MapPost("/api/v1/push/devices", async (RegisterPushDeviceRequest request, HttpContext context, RedisStateStore stateStore) =>
{
    if (string.IsNullOrWhiteSpace(request.Token) || request.Token.Length > 4096 ||
        request.Platform is not ("android" or "ios" or "web"))
    {
        return Results.BadRequest(new { error = "A valid FCM token and platform are required." });
    }

    var session = HmacSigningMiddleware.GetSession(context);
    await stateStore.SavePushTokenAsync(session.SessionId, request.Platform, request.Token, session.ExpiresAt);
    return Results.NoContent();
});

app.MapGet("/push-test", () => Results.Content(PushTestPage.Html, "text/html; charset=utf-8"));

app.MapGet("/push-test/devices", async (RedisStateStore stateStore, CancellationToken cancellationToken) =>
{
    var devices = await stateStore.GetPushDevicesAsync(cancellationToken);
    return Results.Ok(new
    {
        count = devices.Count,
        devices = devices.Select(device => new
        {
            platform = device.Platform,
            tokenPreview = MaskToken(device.Token)
        })
    });
});

app.MapPost("/push-test/send", async (
    IPushNotificationProvider provider,
    RedisStateStore stateStore,
    CancellationToken cancellationToken) =>
{
    if (!provider.IsConfigured)
    {
        return Results.Json(
            new
            {
                error = "FCM sending is not configured. Set Firebase__ServiceAccountPath or GOOGLE_APPLICATION_CREDENTIALS to a Firebase service account JSON file."
            },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var devices = await stateStore.GetPushDevicesAsync(cancellationToken);
    if (devices.Count == 0)
    {
        return Results.Ok(new
        {
            sent = 0,
            failed = 0,
            message = "No registered devices. Open the app, sign in, and allow notifications first."
        });
    }

    var sent = 0;
    var failed = 0;
    var errors = new List<string>();
    foreach (var device in devices)
    {
        try
        {
            await provider.SendAsync(
                device.Token,
                "JomaV4 test notification",
                "Push notifications are working.",
                cancellationToken);
            sent++;
        }
        catch (Exception exception)
        {
            failed++;
            errors.Add(exception.GetBaseException().Message);
        }
    }

    return Results.Ok(new
    {
        sent,
        failed,
        message = $"Sent to {sent} device(s); {failed} failed.",
        errors
    });
});

app.Run();

static bool IsValidOtpCode(string? code) =>
    code is not null && code.Length == 6 && code.All(char.IsAsciiDigit);

static string MaskToken(string token) =>
    token.Length <= 10 ? "***" : $"{token[..6]}...{token[^4..]}";

static void LoadDotEnv(string path)
{
    if (!File.Exists(path))
    {
        return;
    }

    foreach (var rawLine in File.ReadAllLines(path))
    {
        var line = rawLine.Trim();
        if (line.Length == 0 || line.StartsWith('#'))
        {
            continue;
        }

        var separatorIndex = line.IndexOf('=');
        if (separatorIndex <= 0)
        {
            continue;
        }

        var key = line[..separatorIndex].Trim();
        var value = line[(separatorIndex + 1)..].Trim();
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') ||
             (value[0] == '\'' && value[^1] == '\'')))
        {
            value = value[1..^1];
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
        {
            Environment.SetEnvironmentVariable(key, value);
        }
    }
}

public partial class Program { }

public sealed record SignupRequest(string? Username, string? PhoneNumber);
public sealed record RequestOtpRequest(string? PhoneNumber);
public sealed record VerifyOtpRequest(string? PhoneNumber, string? Code);
public sealed record RegisterPushDeviceRequest(string? Platform, string? Token);
public sealed record AppVersionResponse(
    string MinimumSupportedVersion,
    string LatestVersion,
    string? UpdateUrl);
