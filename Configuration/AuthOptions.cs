namespace jomav4_api.Configuration;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string Mode { get; init; } = "Production";
    public string OtpHashKey { get; init; } = string.Empty;
    public int OtpLifetimeSeconds { get; init; } = 300;
    public int SessionLifetimeDays { get; init; } = 30;

    public bool IsDevelopmentMode => string.Equals(Mode, "Development", StringComparison.Ordinal);
}
