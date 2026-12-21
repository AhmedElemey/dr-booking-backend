using System.Net;

using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

using Microsoft.Extensions.Options;

using Moonlight.Api.Common;

namespace Moonlight.Api.Infrastructure.Storage;

public interface IPhotoStorage
{
    // Stores the file under a sub-folder of the public uploads root (doctor photos) and returns its public path (e.g. /uploads/doctors/abc.jpg).
    Task<string> SaveAsync(string fileName, Stream content, CancellationToken ct, string folder = "doctors");

    /// <summary>Opens a stored photo for streaming back, or returns null when it does not exist.</summary>
    Task<Stream?> OpenAsync(string folder, string fileName, CancellationToken ct);

    /// <summary>
    /// Deletes a photo the row used to point at, given the folder it was stored in and the public URL (or path) that was
    /// stored for it. A value that is not a plain file under that folder, and an object that is already gone, are both
    /// ignored.
    /// </summary>
    Task DeleteAsync(string folder, string publicPath, CancellationToken ct);
}

// Local disk for development; an S3-compatible implementation replaces it in production (M6).
public sealed class LocalDiskPhotoStorage(IOptions<StorageOptions> options, IHostEnvironment environment) : IPhotoStorage
{
    public static string Root(StorageOptions options, IHostEnvironment environment) =>
        Path.IsPathRooted(options.Path) ? options.Path : Path.Combine(environment.ContentRootPath, options.Path);

    public async Task<string> SaveAsync(string fileName, Stream content, CancellationToken ct, string folder = "doctors")
    {
        var safeFolder = Path.GetFileName(folder);
        var directory = Path.Combine(Root(options.Value, environment), safeFolder);
        Directory.CreateDirectory(directory);
        await using var file = File.Create(Path.Combine(directory, Path.GetFileName(fileName)));
        await content.CopyToAsync(file, ct);
        return $"{options.Value.RequestPath.TrimEnd('/')}/{safeFolder}/{Path.GetFileName(fileName)}";
    }

    public Task<Stream?> OpenAsync(string folder, string fileName, CancellationToken ct)
    {
        var path = Path.Combine(Root(options.Value, environment), Path.GetFileName(folder), Path.GetFileName(fileName));
        return Task.FromResult<Stream?>(File.Exists(path) ? File.OpenRead(path) : null);
    }

    public Task DeleteAsync(string folder, string publicPath, CancellationToken ct)
    {
        if (!PhotoRequest.TryResolvePublicPath(options.Value.RequestPath, publicPath, folder, out var fileName))
        {
            return Task.CompletedTask;
        }

        var path = Path.Combine(Root(options.Value, environment), folder, fileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }
}

// Doctor photos in an S3-compatible bucket (Backblaze B2 and friends). The bucket stays private: the API streams each photo
// back on the public path the doctor row already stores, so a deploy no longer wipes the photos.
public sealed class S3PhotoStorage(IAmazonS3 client, string bucket, string requestPath) : IPhotoStorage
{
    public static IPhotoStorage? TryCreate(StorageOptions options)
    {
        var settings = new[] { options.PhotosBucket, options.PhotosEndpoint, options.PhotosAccessKeyId, options.PhotosSecretAccessKey };
        if (settings.All(string.IsNullOrWhiteSpace))
        {
            return null;
        }

        if (settings.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException(
                "Storage:PhotosBucket, PhotosEndpoint, PhotosAccessKeyId and PhotosSecretAccessKey must all be set to use S3 storage for doctor photos, or all left empty to use local disk.");
        }

        // The same endpoint rule as the patient-file bucket: a corrupted value must stop the host, not the first photo request.
        if (!S3Endpoint.IsUsable(options.PhotosEndpoint!, out var endpointProblem))
        {
            throw new InvalidOperationException(
                "Storage:PhotosEndpoint must be a single absolute https URL such as https://s3.eu-central-003.backblazeb2.com. " + endpointProblem);
        }

        var config = new AmazonS3Config
        {
            ServiceURL = options.PhotosEndpoint,
            ForcePathStyle = true,
            AuthenticationRegion = string.IsNullOrWhiteSpace(options.PhotosRegion) ? "auto" : options.PhotosRegion,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        var client = new AmazonS3Client(new BasicAWSCredentials(options.PhotosAccessKeyId, options.PhotosSecretAccessKey), config);
        return new S3PhotoStorage(client, options.PhotosBucket, options.RequestPath);
    }

    public async Task<string> SaveAsync(string fileName, Stream content, CancellationToken ct, string folder = "doctors")
    {
        var key = $"{Path.GetFileName(folder)}/{Path.GetFileName(fileName)}";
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
        return $"{requestPath.TrimEnd('/')}/{key}";
    }

    public async Task<Stream?> OpenAsync(string folder, string fileName, CancellationToken ct)
    {
        var key = $"{Path.GetFileName(folder)}/{Path.GetFileName(fileName)}";
        try
        {
            using var response = await client.GetObjectAsync(bucket, key, ct);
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

    public async Task DeleteAsync(string folder, string publicPath, CancellationToken ct)
    {
        if (!PhotoRequest.TryResolvePublicPath(requestPath, publicPath, folder, out var fileName))
        {
            return;
        }

        try
        {
            await client.DeleteObjectAsync(bucket, $"{folder}/{fileName}", ct);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Already gone, which is the state the caller wanted.
        }
    }
}

// Patient record attachments: kept outside the public uploads root and only ever read back through the authorized endpoints.
public interface IRecordFileStorage
{
    /// <summary>
    /// Stores the file and returns its key. A patient's file is a plain file name; a doctor's syndicate card sits in its
    /// own folder in the same private bucket, so its key is "doctor-verification/name" (Ahmed, Dec 21, 2026).
    /// </summary>
    Task<string> SaveAsync(string fileName, Stream content, CancellationToken ct, string folder = "");

    /// <summary>Opens the file, or returns null when the key does not exist.</summary>
    Task<Stream?> OpenAsync(string key, CancellationToken ct);

    Task DeleteAsync(string key, CancellationToken ct);
}

public sealed class LocalDiskRecordFileStorage(IOptions<StorageOptions> options, IHostEnvironment environment) : IRecordFileStorage
{
    public static string Root(StorageOptions options, IHostEnvironment environment) =>
        Path.IsPathRooted(options.RecordsPath) ? options.RecordsPath : Path.Combine(environment.ContentRootPath, options.RecordsPath);

    public async Task<string> SaveAsync(string fileName, Stream content, CancellationToken ct, string folder = "")
    {
        var (directory, key) = RecordKeys.Locate(Root(options.Value, environment), folder, fileName);
        Directory.CreateDirectory(directory);
        await using var file = File.Create(Path.Combine(directory, RecordKeys.Split(key).File));
        await content.CopyToAsync(file, ct);
        return key;
    }

    public Task<Stream?> OpenAsync(string key, CancellationToken ct)
    {
        var (directory, _) = RecordKeys.LocateKey(Root(options.Value, environment), key);
        var path = Path.Combine(directory, RecordKeys.Split(key).File);
        return Task.FromResult<Stream?>(File.Exists(path) ? File.OpenRead(path) : null);
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        var (directory, _) = RecordKeys.LocateKey(Root(options.Value, environment), key);
        var path = Path.Combine(directory, RecordKeys.Split(key).File);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }
}
