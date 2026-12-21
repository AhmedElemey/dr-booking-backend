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
    public async Task<string> SaveAsync(string fileName, Stream content, CancellationToken ct, string folder = "")
    {
        var key = RecordKeys.Build(folder, fileName);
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
            using var response = await client.GetObjectAsync(bucket, RecordKeys.Normalize(key), ct);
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
        client.DeleteObjectAsync(bucket, RecordKeys.Normalize(key), ct);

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

// A private-bucket key is a plain file name for a patient's file, and one folder deep for a doctor's syndicate card. Both
// sides go through here so a key can never carry a path out of the folder it belongs to.
internal static class RecordKeys
{
    public const string DoctorVerification = "doctor-verification";

    public static string Build(string folder, string fileName) =>
        string.IsNullOrWhiteSpace(folder) ? SafeFile(fileName) : $"{SafeFolder(folder)}/{SafeFile(fileName)}";

    public static string Normalize(string key) =>
        string.IsNullOrWhiteSpace(key) ? "" : Build(Split(key).Folder, Split(key).File);

    public static (string Folder, string File) Split(string key)
    {
        var parts = key.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => ("", ""),
            1 => ("", SafeFile(parts[0])),
            _ => (SafeFolder(parts[^2]), SafeFile(parts[^1])),
        };
    }

    public static (string Directory, string Key) Locate(string root, string folder, string fileName)
    {
        var key = Build(folder, fileName);
        var (keyFolder, _) = Split(key);
        return string.IsNullOrEmpty(keyFolder) ? (root, key) : (System.IO.Path.Combine(root, keyFolder), key);
    }

    /// <summary>The folder and file an existing key already names: "name" stays at the root, "folder/name" goes in it.</summary>
    public static (string Directory, string Key) LocateKey(string root, string key)
    {
        var (folder, file) = Split(key);
        return string.IsNullOrEmpty(folder)
            ? (root, file)
            : (System.IO.Path.Combine(root, folder), $"{folder}/{file}");
    }

    // A folder or a file name is one plain segment: no separator, and neither "." nor "..". Both are refused rather than
    // trimmed away, because a key that walks out of its folder is a bug or a bad configuration, not something to guess
    // at (Ahmed, Dec 21, 2026). Every caller builds the name itself, so no client file name reaches this.
    private static string SafeFolder(string folder) => SafeSegment(folder, "folder");

    private static string SafeFile(string fileName) => SafeSegment(fileName, "file name");

    private static string SafeSegment(string value, string what)
    {
        var name = (value ?? "").Trim();
        if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\\'))
        {
            throw new ArgumentException($"'{value}' is not a usable {what} in a private file key.", what);
        }

        return name;
    }
}

// A doctor's syndicate card. The bucket is the deployment owner's: this code only reads its name from configuration and
// never creates one. The card goes in the folder named here, inside the patient-files bucket already in use.
public interface IVerificationCardStorage
{
    /// <summary>Stores the card and returns its key inside that bucket.</summary>
    Task<string> SaveAsync(string fileName, Stream content, CancellationToken ct);

    Task<Stream?> OpenAsync(string key, CancellationToken ct);

    Task DeleteAsync(string key, CancellationToken ct);
}

// The card in a folder of the patient-files bucket, for a deployment that has already set that bucket up and would rather
// not hold a second key. The folder name comes from configuration.
public sealed class FolderVerificationCardStorage(IRecordFileStorage storage, string folder) : IVerificationCardStorage
{
    private readonly string _folder = string.IsNullOrWhiteSpace(folder) ? RecordKeys.DoctorVerification : folder.Trim();

    public Task<string> SaveAsync(string fileName, Stream content, CancellationToken ct) => storage.SaveAsync(fileName, content, ct, _folder);

    public Task<Stream?> OpenAsync(string key, CancellationToken ct) => storage.OpenAsync(key, ct);

    public Task DeleteAsync(string key, CancellationToken ct) => storage.DeleteAsync(key, ct);
}
