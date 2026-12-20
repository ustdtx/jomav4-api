using jomav4_api.Configuration;

namespace jomav4_api.Middleware;

public sealed class AppVersionMiddleware(RequestDelegate next, AppVersionOptions options)
{
    public const string MinimumVersionHeader = "X-Minimum-App-Version";
    private const string AppVersionHeader = "X-App-Version";

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith("/api/v1/", StringComparison.Ordinal) ||
            path == "/api/v1/app-version" ||
            path == "/api/v1/health")
        {
            await next(context);
            return;
        }

        if (!Version.TryParse(context.Request.Headers[AppVersionHeader], out var clientVersion))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "A valid X-App-Version header is required." });
            return;
        }

        if (Version.TryParse(options.MinimumSupportedVersion, out var minimumVersion) &&
            clientVersion < minimumVersion)
        {
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            context.Response.Headers[MinimumVersionHeader] = options.MinimumSupportedVersion;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "This app version is no longer supported.",
                minimumSupportedVersion = options.MinimumSupportedVersion,
                latestVersion = options.LatestVersion,
                updateUrl = options.UpdateUrl
            });
            return;
        }

        await next(context);
    }
}
