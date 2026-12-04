using System.Collections.Concurrent;
using System.Net;
using System.Text;

using Amazon.Runtime;
using Amazon.S3;

using Moonlight.Api.Common;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Tests;

// The S3 implementation against a tiny in-process S3 look-alike (path-style PUT, GET, DELETE), so the real SDK code path
// runs without a network or a bucket.
public sealed class RecordFileStorageTests
{
    [Fact]
    public void No_bucket_settings_means_local_disk()
    {
        Assert.Null(S3RecordFileStorage.TryCreate(new StorageOptions()));
    }

    [Theory]
    [InlineData("", "https://x.example", "id", "secret")]
    [InlineData("bucket", "", "id", "secret")]
    [InlineData("bucket", "https://x.example", "", "secret")]
    [InlineData("bucket", "https://x.example", "id", "")]
    public void Partly_configured_bucket_is_an_error_not_a_silent_fallback(string bucket, string endpoint, string id, string secret)
    {
        var options = new StorageOptions { RecordsBucket = bucket, RecordsEndpoint = endpoint, RecordsAccessKeyId = id, RecordsSecretAccessKey = secret };
        Assert.Throws<InvalidOperationException>(() => S3RecordFileStorage.TryCreate(options));
    }

    [Fact]
    public async Task Save_open_delete_round_trip_against_the_bucket()
    {
        using var s3 = new FakeS3();
        var storage = Storage(s3);
        var payload = Encoding.UTF8.GetBytes("%PDF-1.4 hello");

        var key = await storage.SaveAsync("../../evil/abc.pdf", new MemoryStream(payload), CancellationToken.None);
        Assert.Equal("abc.pdf", key);
        Assert.True(s3.Objects.ContainsKey("/patient-files/abc.pdf"));

        await using (var opened = await storage.OpenAsync(key, CancellationToken.None))
        {
            Assert.NotNull(opened);
            using var copy = new MemoryStream();
            await opened!.CopyToAsync(copy);
            Assert.Equal(payload, copy.ToArray());
        }

        await storage.DeleteAsync(key, CancellationToken.None);
        Assert.Null(await storage.OpenAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task Opening_a_missing_key_returns_null()
    {
        using var s3 = new FakeS3();
        var storage = Storage(s3);

        Assert.Null(await storage.OpenAsync("nope.pdf", CancellationToken.None));
    }

    // Built directly, not through TryCreate: this test drives the real SDK against an in-process S3 look-alike over http
    // on loopback, which the production endpoint rule (a single https URL) deliberately refuses.
    private static S3RecordFileStorage Storage(FakeS3 s3, string bucket = "patient-files") =>
        new(
            new AmazonS3Client(
                new BasicAWSCredentials("test-id", "test-secret"),
                new AmazonS3Config
                {
                    ServiceURL = s3.Endpoint,
                    ForcePathStyle = true,
                    AuthenticationRegion = "auto",
                    RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                    ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                }),
            bucket);

    private sealed class FakeS3 : IDisposable
    {
        private readonly HttpListener listener = new();
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new();
        public string Endpoint { get; }

        public FakeS3()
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

                var path = ctx.Request.Url!.AbsolutePath;
                switch (ctx.Request.HttpMethod)
                {
                    case "PUT":
                        using (var ms = new MemoryStream())
                        {
                            await ctx.Request.InputStream.CopyToAsync(ms);
                            Objects[path] = Unchunk(ms.ToArray());
                        }

                        ctx.Response.StatusCode = 200;
                        ctx.Response.Headers["ETag"] = "\"fake\"";
                        break;
                    case "GET" when Objects.TryGetValue(path, out var body):
                        ctx.Response.StatusCode = 200;
                        await ctx.Response.OutputStream.WriteAsync(body);
                        break;
                    case "DELETE":
                        Objects.TryRemove(path, out _);
                        ctx.Response.StatusCode = 204;
                        break;
                    default:
                        ctx.Response.StatusCode = 404;
                        ctx.Response.ContentType = "application/xml";
                        await ctx.Response.OutputStream.WriteAsync(
                            Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><Error><Code>NoSuchKey</Code><Message>missing</Message></Error>"));
                        break;
                }

                ctx.Response.Close();
            }
        }

        // The SDK may send aws-chunked bodies: strip "<hex>;chunk-signature=...\r\n" framing when present.
        private static byte[] Unchunk(byte[] raw)
        {
            var text = Encoding.Latin1.GetString(raw);
            if (!text.Contains(";chunk-signature=", StringComparison.Ordinal))
            {
                return raw;
            }

            var output = new MemoryStream();
            var pos = 0;
            while (pos < raw.Length)
            {
                var lineEnd = text.IndexOf("\r\n", pos, StringComparison.Ordinal);
                var header = text[pos..lineEnd];
                var size = Convert.ToInt32(header.Split(';')[0], 16);
                pos = lineEnd + 2;
                if (size == 0)
                {
                    break;
                }

                output.Write(raw, pos, size);
                pos += size + 2;
            }

            return output.ToArray();
        }

        public void Dispose() => listener.Close();
    }
}

public sealed class RecordStorageStartupTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    [Fact]
    public void The_host_does_not_start_when_the_s3_settings_are_incomplete()
    {
        using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new() { ["Storage:RecordsBucket"] = "patient-files" });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Storage:RecordsBucket", error.ToString());
    }
}
