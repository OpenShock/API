using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using OpenShock.Common.Options;
using OpenShock.Common.Utils;

namespace OpenShock.Common.Services.Avatars;

/// <summary>Keeps avatars in a bucket of any S3-compatible service.</summary>
public sealed class S3AvatarStorage : IAvatarStorage, IDisposable
{
    // An upload always gets a new key, so what a key holds never changes.
    private const string CacheControl = "public, max-age=31536000, immutable";

    private readonly AmazonS3Client _client;
    private readonly string _bucket;

    public S3AvatarStorage(AvatarS3Options options)
    {
        _bucket = options.Bucket ?? throw new ArgumentException("Bucket is required.", nameof(options));

        _client = new AmazonS3Client(
            new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey),
            new AmazonS3Config
            {
                ServiceURL = options.ServiceUrl?.AbsoluteUri ?? throw new ArgumentException("ServiceUrl is required.", nameof(options)),
                AuthenticationRegion = options.Region,
                ForcePathStyle = options.ForcePathStyle,
                // The SDK's default is to add a CRC32 checksum to every upload and expect one on every
                // download. Not every S3-compatible service implements those.
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
            });
    }

    public bool IsConfigured => true;

    public async Task PutAsync(Guid userId, Guid avatarId, byte[] image, string contentType, CancellationToken cancellationToken = default)
    {
        using var body = new MemoryStream(image, writable: false);

        var request = new PutObjectRequest
        {
            BucketName = _bucket,
            Key = UserImageUrls.GetAvatarObjectKey(userId, avatarId),
            InputStream = body,
            AutoCloseStream = false,
            ContentType = contentType,
            // Sent as one signed body. The chunked signing the SDK would use otherwise is something
            // Cloudflare R2 does not accept.
            UseChunkEncoding = false
        };
        request.Headers.CacheControl = CacheControl;

        await _client.PutObjectAsync(request, cancellationToken);
    }

    public async Task DeleteAsync(Guid userId, Guid avatarId, CancellationToken cancellationToken = default)
    {
        // S3 answers a delete of a missing key with success, which is what the interface promises.
        await _client.DeleteObjectAsync(_bucket, UserImageUrls.GetAvatarObjectKey(userId, avatarId), cancellationToken);
    }

    public async IAsyncEnumerable<StoredAvatarObject> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = UserImageUrls.AvatarKeyPrefix };

        while (true)
        {
            var response = await _client.ListObjectsV2Async(request, cancellationToken);

            // Null rather than empty when a page has nothing.
            foreach (var s3Object in response.S3Objects ?? [])
            {
                yield return new StoredAvatarObject(s3Object.Key, (s3Object.LastModified ?? DateTime.MinValue).ToUniversalTime());
            }

            if (response.IsTruncated != true) yield break;
            request.ContinuationToken = response.NextContinuationToken;
        }
    }

    public void Dispose() => _client.Dispose();
}
