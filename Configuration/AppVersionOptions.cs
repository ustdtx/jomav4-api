namespace jomav4_api.Configuration;

public sealed class AppVersionOptions
{
    public const string SectionName = "AppVersion";

    public string MinimumSupportedVersion { get; init; } = "1.0.0";
    public string LatestVersion { get; init; } = "1.0.0";
    public string? UpdateUrl { get; init; }
    public string? AndroidUpdateUrl { get; init; }
}
