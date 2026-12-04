using System.Net;

using Amazon.Runtime;
using Amazon.S3;

using Moonlight.Api.Common;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Tests;

// Doctor photos: the public route only ever serves /uploads/doctors/<plain name>, a partial bucket config stops the host
// instead of failing the first photo request, and a missing object is a miss rather than an error.
public sealed class PhotoStorageTests
{
    [Theory]
    [InlineData("doctors", "abc.jpg", true, "abc.jpg")]
    [InlineData("doctors", "photo-1.png", true, "photo-1.png")]
    // Only the doctors folder is public; private-records holds patient files and must never be served from here.
    [InlineData("private-records", "abc.pdf", false, "")]
    [InlineData("Doctors", "abc.jpg", false, "")]
    // A path, a traversal and its encoded form.
    [InlineData("doctors", "../appsettings.json", false, "")]
    [InlineData("doctors", "..%2F..%2Fappsettings.json", false, "")]
    [InlineData("doctors", "sub/abc.jpg", false, "")]
    [InlineData("doctors", "sub\\abc.jpg", false, "")]
    [InlineData("doctors", "", false, "")]
    public void Only_a_plain_file_in_the_doctors_folder_is_served(string folder, string file, bool served, string name)
    {
        Assert.Equal(served, PhotoRequest.TryResolve(folder, file, out var resolved));
        Assert.Equal(name, resolved);
    }

    [Fact]
    public void Empty_photo_settings_mean_local_disk()
    {
        Assert.Null(S3PhotoStorage.TryCreate(new StorageOptions()));
    }

    [Theory]
    [InlineData("drbooking-doctor-photos", "", "id", "secret")]
    [InlineData("drbooking-doctor-photos", "https://s3.eu-central-003.backblazeb2.com", "", "secret")]
    [InlineData("drbooking-doctor-photos", "https://s3.eu-central-003.backblazeb2.com", "id", "")]
    [InlineData("", "https://s3.eu-central-003.backblazeb2.com", "id", "secret")]
    public void Partly_configured_photo_bucket_is_an_error(string bucket, string endpoint, string id, string secret)
    {
        var options = new StorageOptions { PhotosBucket = bucket, PhotosEndpoint = endpoint, PhotosAccessKeyId = id, PhotosSecretAccessKey = secret };

        Assert.Throws<InvalidOperationException>(() => S3PhotoStorage.TryCreate(options));
    }

    [Theory]
    [InlineData("http://example.com")]
    [InlineData("https://account-id.r2.cloudflarestorage.com//s3.eu-central-003.backblazeb2.com")]
    [InlineData("https://s3.eu-central-003.backblazeb2.com/doctor-photos")]
    [InlineData("https://s3.eu-central-003.backblazeb2.com ")]
    public void A_corrupted_photo_endpoint_stops_the_host(string endpoint)
    {
        var options = new StorageOptions
        {
            PhotosBucket = "drbooking-doctor-photos",
            PhotosEndpoint = endpoint,
            PhotosAccessKeyId = "id",
            PhotosSecretAccessKey = "secret",
        };

        var error = Assert.Throws<InvalidOperationException>(() => S3PhotoStorage.TryCreate(options));

        Assert.Contains("Storage:PhotosEndpoint", error.Message);
    }

    [Fact]
    public async Task A_missing_object_is_a_miss_not_an_error()
    {
        using var bucket = new MissingObjectS3();
        var storage = new S3PhotoStorage(Client(bucket.Endpoint), "drbooking-doctor-photos", "/uploads");

        Assert.Null(await storage.OpenAsync("doctors", "missing.jpg", CancellationToken.None));
    }

    private static AmazonS3Client Client(string endpoint) =>
        new(
            new BasicAWSCredentials("test-id", "test-secret"),
            new AmazonS3Config
            {
                ServiceURL = endpoint,
                ForcePathStyle = true,
                AuthenticationRegion = "auto",
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            });

    // Answers 404 to every GET with the body S3 sends for a key that was never written.
    private sealed class MissingObjectS3 : IDisposable
    {
        private const string NoSuchKey = "<Error><Code>NoSuchKey</Code><Message>The specified key does not exist.</Message></Error>";
        private readonly HttpListener listener = new();

        public MissingObjectS3()
        {
            var port = new Random().Next(20000, 40000);
            while (true)
            {
                try
                {
                    listener.Prefixes.Clear();
                    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                    listener.Start();
                    break;
                }
                catch (HttpListenerException)
                {
                    port++;
                }
            }

            Endpoint = $"http://127.0.0.1:{port}";
            _ = Task.Run(Loop);
        }

        public string Endpoint { get; }

        public void Dispose() => listener.Close();

        private async Task Loop()
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync();
                }
                catch
                {
                    return;
                }

                var payload = System.Text.Encoding.UTF8.GetBytes(NoSuchKey);
                ctx.Response.StatusCode = 404;
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
        }
    }
}
