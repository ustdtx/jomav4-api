using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using jomav4_api.Configuration;

namespace jomav4_api.Services;

public sealed class CdnStorageService(CdnOptions options)
{
    private readonly Lazy<IAmazonS3> _client = new(() => CreateClient(options));

    public bool IsConfigured => options.IsConfigured;

    public string BucketName => options.BucketName;

    public string PublicUrl => options.PublicUrl;

    public async Task<string> CheckHealthAsync(CancellationToken cancellationToken)
    {
        if (!options.IsConfigured)
        {
            throw new InvalidOperationException("CDN storage is not configured.");
        }

        var response = await _client.Value.ListObjectsV2Async(
            new ListObjectsV2Request
            {
                BucketName = options.BucketName,
                MaxKeys = 1
            },
            cancellationToken);

        var count = response.S3Objects?.Count ?? 0;
        return $"bucket reachable ({count} object(s) sampled)";
    }

    private static IAmazonS3 CreateClient(CdnOptions cdnOptions)
    {
        var credentials = new BasicAWSCredentials(cdnOptions.AccessKeyId, cdnOptions.SecretAccessKey);
        var config = new AmazonS3Config
        {
            ServiceURL = cdnOptions.EndpointUrl,
            ForcePathStyle = true,
            AuthenticationRegion = string.IsNullOrWhiteSpace(cdnOptions.Region) ? "auto" : cdnOptions.Region
        };
        return new AmazonS3Client(credentials, config);
    }
}
