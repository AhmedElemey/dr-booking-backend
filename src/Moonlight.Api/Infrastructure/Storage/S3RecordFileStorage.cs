using System.Net;

using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

using Microsoft.Extensions.Options;

using Moonlight.Api.Common;

namespace Moonlight.Api.Infrastructure.Storage;

// Patient record attachments in a private S3-compatible bucket (Cloudflare R2, Backblaze B2, MinIO, AWS S3).
// The bucket is never public: files are only ever read back through the authorized API endpoints. Keys are the same
// file names the local-disk implementation uses, so the database rows do not change.
public sealed class S3RecordFileStorage(IAmazonS3 client, string bucket) : IRecordFileStorage
{
    // Attachments are capped at 10 MB (RecordsService.MaxAttachmentBytes), so a buffered read is fine and the S3 response
    // is released before the caller gets the stream.
    public async Task<string> SaveAsync(string fileName, Stream content, CancellationToken ct)
    {
        var key = Path.GetFileName(fileName);
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        await client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = buffer,
            AutoCloseStream = false,
            DisablePayloadSigning = false,
        }, ct);
        return key;
    }

    public async Task<Stream?> OpenAsync(string key, CancellationToken ct)
    {
        try
        {
            using var response = await client.GetObjectAsync(bucket, Path.GetFileName(key), ct);
            var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer, ct);
            buffer.Position = 0;
            return buffer;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct) =>
        client.DeleteObjectAsync(bucket, Path.GetFileName(key), ct);

    // Builds the storage from options. Partly configured S3 is an error, never a silent fallback to local disk.
    public static IRecordFileStorage? TryCreate(StorageOptions options)
    {
        var settings = new[] { options.RecordsBucket, options.RecordsEndpoint, options.RecordsAccessKeyId, options.RecordsSecretAccessKey };
        if (settings.All(string.IsNullOrWhiteSpace))
        {
            return null;
        }

        if (settings.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException(
                "Storage:RecordsBucket, RecordsEndpoint, RecordsAccessKeyId and RecordsSecretAccessKey must all be set to use S3 storage for patient files, or all left empty to use local disk.");
        }

        // A corrupted endpoint (two hosts glued together, a leftover provider host, a path) connects only far from the
        // deploy that caused it: the first upload fails with a TLS handshake error instead. Refuse to start instead.
        if (!S3Endpoint.IsUsable(options.RecordsEndpoint!, out var endpointProblem))
        {
            throw new InvalidOperationException(
                "Storage:RecordsEndpoint must be a single absolute https URL such as https://s3.eu-central-003.backblazeb2.com, or http only for a loopback host. " + endpointProblem);
        }

        var config = new AmazonS3Config
        {
            ServiceURL = options.RecordsEndpoint,
            ForcePathStyle = true,
            AuthenticationRegion = string.IsNullOrWhiteSpace(options.RecordsRegion) ? "auto" : options.RecordsRegion,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        var client = new AmazonS3Client(new BasicAWSCredentials(options.RecordsAccessKeyId, options.RecordsSecretAccessKey), config);
        return new S3RecordFileStorage(client, options.RecordsBucket);
    }
}
