using System.Collections.Concurrent;
using System.Net;
using System.Text;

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
        var options = new StorageOptions
        {
            RecordsBucket = "patient-files",
            RecordsEndpoint = s3.Endpoint,
            RecordsAccessKeyId = "test-id",
            RecordsSecretAccessKey = "test-secret",
        };
        var storage = S3RecordFileStorage.TryCreate(options)!;
        var payload = Encoding.UTF8.GetBytes("%PDF-1.4 hello");

        // A name is one segment: the storage is handed "abc.pdf", never a path (see the test below for what a path gets).
        var key = await storage.SaveAsync("abc.pdf", new MemoryStream(payload), CancellationToken.None);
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
    public async Task A_key_that_walks_out_of_its_folder_is_refused()
    {
        using var s3 = new FakeS3();
        var storage = S3RecordFileStorage.TryCreate(new StorageOptions
        {
            RecordsBucket = "patient-files",
            RecordsEndpoint = s3.Endpoint,
            RecordsAccessKeyId = "test-id",
            RecordsSecretAccessKey = "test-secret",
        })!;
        var cards = new FolderVerificationCardStorage(storage, "doctor-verification");

        // "." and ".." are not file names, in either direction: a card cannot be written outside its folder or read from
        // outside it, and a path is refused rather than trimmed down to its last segment (Ahmed, Dec 21, 2026).
        await Assert.ThrowsAsync<ArgumentException>(() => cards.SaveAsync("../patient-notes.pdf", new MemoryStream(new byte[] { 1 }), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.SaveAsync("../../evil/abc.pdf", new MemoryStream(new byte[] { 1 }), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => cards.SaveAsync("..", new MemoryStream(new byte[] { 1 }), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.SaveAsync("card.png", new MemoryStream(new byte[] { 1 }), CancellationToken.None, ".."));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.OpenAsync("doctor-verification/../patient-notes.pdf", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => new FolderVerificationCardStorage(storage, "..").SaveAsync("card.png", new MemoryStream(new byte[] { 1 }), CancellationToken.None));
        Assert.Empty(s3.Objects);

        // The ordinary key still lands one folder deep.
        Assert.Equal("doctor-verification/card.png", await cards.SaveAsync("card.png", new MemoryStream(new byte[] { 1 }), CancellationToken.None));
        Assert.True(s3.Objects.ContainsKey("/patient-files/doctor-verification/card.png"));
    }

    [Fact]
    public async Task Opening_a_missing_key_returns_null()
    {
        using var s3 = new FakeS3();
        var storage = S3RecordFileStorage.TryCreate(new StorageOptions
        {
            RecordsBucket = "patient-files",
            RecordsEndpoint = s3.Endpoint,
            RecordsAccessKeyId = "a",
            RecordsSecretAccessKey = "b",
        })!;

        Assert.Null(await storage.OpenAsync("nope.pdf", CancellationToken.None));
    }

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
