namespace jomav4_api.Configuration;

public sealed class CdnOptions
{
    public string BucketName { get; init; } = string.Empty;
    public string Region { get; init; } = "auto";
    public string EndpointUrl { get; init; } = string.Empty;
    public string PublicUrl { get; init; } = string.Empty;
    public string AccessKeyId { get; init; } = string.Empty;
    public string SecretAccessKey { get; init; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BucketName) &&
        !string.IsNullOrWhiteSpace(EndpointUrl) &&
        !string.IsNullOrWhiteSpace(AccessKeyId) &&
        !string.IsNullOrWhiteSpace(SecretAccessKey);
}
