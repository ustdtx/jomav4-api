using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using jomav4_api.Services;

namespace jomav4_api.Middleware;

public sealed partial class HmacSigningMiddleware(
    RequestDelegate next,
    RedisStateStore stateStore)
{
    public const string ResponseSignatureHeader = "X-Response-Signature";
    private const string SessionTokenHeader = "X-Session-Token";
    private const string RequestTimestampHeader = "X-Request-Timestamp";
    private const string RequestNonceHeader = "X-Request-Nonce";
    private const string RequestSignatureHeader = "X-Request-Signature";
    private const string SessionItemKey = "authenticated-session";
    private static readonly TimeSpan AllowedClockSkew = TimeSpan.FromMinutes(5);

    public async Task InvokeAsync(HttpContext context)
    {
        if (!RequiresSignature(context.Request))
        {
            await next(context);
            return;
        }

        var request = context.Request;
        var sessionToken = request.Headers[SessionTokenHeader].ToString();
        var timestamp = request.Headers[RequestTimestampHeader].ToString();
        var nonce = request.Headers[RequestNonceHeader].ToString();
        var signature = request.Headers[RequestSignatureHeader].ToString();
        if (string.IsNullOrWhiteSpace(sessionToken) ||
            !long.TryParse(timestamp, out var unixTimestamp) ||
            !NoncePattern().IsMatch(nonce) ||
            string.IsNullOrWhiteSpace(signature) ||
            unixTimestamp < DateTimeOffset.MinValue.ToUnixTimeSeconds() ||
            unixTimestamp > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Missing or invalid request signature headers.");
            return;
        }

        var requestTime = DateTimeOffset.FromUnixTimeSeconds(unixTimestamp);
        if ((DateTimeOffset.UtcNow - requestTime).Duration() > AllowedClockSkew)
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Request timestamp is outside the allowed window.");
            return;
        }

        var session = await stateStore.FindSessionAsync(sessionToken, context.RequestAborted);
        if (session is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Session is invalid or expired.");
            return;
        }

        var originalRequestBody = request.Body;
        using var requestBuffer = new MemoryStream();
        await originalRequestBody.CopyToAsync(requestBuffer, context.RequestAborted);
        var requestBytes = requestBuffer.ToArray();
        request.Body = new MemoryStream(requestBytes);

        try
        {
            var requestTarget = $"{request.PathBase}{request.Path}{request.QueryString}";
            var bodyHash = Convert.ToHexStringLower(SHA256.HashData(requestBytes));
            var canonicalRequest = $"{request.Method.ToUpperInvariant()}\n{requestTarget}\n{timestamp}\n{nonce}\n{bodyHash}";
            if (!VerifySignature(session.SigningKey, canonicalRequest, signature))
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Request signature is invalid.");
                return;
            }

            var nonceLifetime = requestTime.Add(AllowedClockSkew) - DateTimeOffset.UtcNow;
            if (nonceLifetime <= TimeSpan.Zero ||
                !await stateStore.TryRegisterNonceAsync(
                    session.SessionId,
                    nonce,
                    nonceLifetime,
                    context.RequestAborted))
            {
                await WriteErrorAsync(context, StatusCodes.Status409Conflict, "Request nonce has already been used.");
                return;
            }

            context.Items[SessionItemKey] = session;
            var originalResponseBody = context.Response.Body;
            await using var responseBuffer = new MemoryStream();
            context.Response.Body = responseBuffer;
            try
            {
                await next(context);
                var responseBytes = responseBuffer.ToArray();
                context.Response.Headers[ResponseSignatureHeader] =
                    CreateResponseSignature(session.SigningKey, context.Response.StatusCode, nonce, responseBytes);
                context.Response.Body = originalResponseBody;
                await originalResponseBody.WriteAsync(responseBytes, context.RequestAborted);
            }
            finally
            {
                context.Response.Body = originalResponseBody;
            }
        }
        finally
        {
            request.Body = originalRequestBody;
        }
    }

    public static AuthenticatedSession GetSession(HttpContext context) =>
        context.Items.TryGetValue(SessionItemKey, out var value) && value is AuthenticatedSession session
            ? session
            : throw new InvalidOperationException("The endpoint requires an authenticated session.");

    private static bool RequiresSignature(HttpRequest request)
    {
        var path = request.Path.Value ?? string.Empty;
        return request.Method != HttpMethods.Options &&
               path.StartsWith("/api/v1/", StringComparison.Ordinal) &&
               path is not "/api/v1/auth/otp" and
                   not "/api/v1/auth/verify" and
                   not "/api/v1/auth/signup" and
                   not "/api/v1/auth/signup/verify" and
                   not "/api/v1/app-version" and
                   not "/api/v1/health";
    }

    private static bool VerifySignature(string base64Key, string canonicalRequest, string signature)
    {
        if (signature.Length != 64)
        {
            return false;
        }

        byte[] provided;
        try
        {
            provided = Convert.FromHexString(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        var key = Convert.FromBase64String(base64Key);
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonicalRequest));
        return CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    private static string CreateResponseSignature(
        string base64Key,
        int statusCode,
        string requestNonce,
        byte[] responseBytes)
    {
        var bodyHash = Convert.ToHexStringLower(SHA256.HashData(responseBytes));
        var canonicalResponse = $"{statusCode}\n{requestNonce}\n{bodyHash}";
        var key = Convert.FromBase64String(base64Key);
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonicalResponse)));
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsJsonAsync(new { error = message });
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex NoncePattern();
}
