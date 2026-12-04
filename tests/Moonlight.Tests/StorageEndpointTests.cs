using Moonlight.Api.Common;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Tests;

// Storage:RecordsEndpoint has to be one absolute https URL. A corrupted value (another host glued in front of it, a
// trailing space, a path) used to reach the S3 client, which accepted it and then failed at the first upload with a TLS
// handshake error, far from the deploy that caused it. These cases are the ones that actually happened.
public sealed class StorageEndpointTests
{
    private static StorageOptions Options(string endpoint) => new()
    {
        RecordsBucket = "drbooking-patient-files",
        RecordsEndpoint = endpoint,
        RecordsAccessKeyId = "test-key",
        RecordsSecretAccessKey = "test-secret",
        RecordsRegion = "eu-central-003",
    };

    [Theory]
    // The R2 host left in front of the B2 host, the value that broke the upload on 4 December.
    [InlineData("https://<r2-account-id>.r2.cloudflarestorage.com//s3.eu-central-003.backblazeb2.com")]
    // A trailing space from a copy and paste.
    [InlineData("https://s3.eu-central-003.backblazeb2.com ")]
    // Plain http to a public host. Only a loopback host may use http.
    [InlineData("http://s3.eu-central-003.backblazeb2.com")]
    [InlineData("http://example.com")]
    // A path on the service root.
    [InlineData("https://s3.eu-central-003.backblazeb2.com/patient-files")]
    // Two URLs separated by a space.
    [InlineData("https://s3.eu-central-003.backblazeb2.com https://example.backblazeb2.com")]
    public void TryCreate_refuses_a_corrupted_endpoint(string endpoint)
    {
        var error = Assert.Throws<InvalidOperationException>(() => S3RecordFileStorage.TryCreate(Options(endpoint)));

        Assert.Contains("Storage:RecordsEndpoint", error.Message);
    }

    [Theory]
    [InlineData("https://s3.eu-central-003.backblazeb2.com")]
    [InlineData("https://s3.eu-central-003.backblazeb2.com/")]
    [InlineData("https://s3.eu-central-003.backblazeb2.com:443")]
    // A local MinIO or the storage test's in-process look-alike is reached over plain http on loopback.
    [InlineData("http://127.0.0.1:9000")]
    [InlineData("http://localhost:9000")]
    [InlineData("http://[::1]:9000")]
    public void TryCreate_accepts_a_valid_endpoint(string endpoint)
    {
        var storage = S3RecordFileStorage.TryCreate(Options(endpoint));

        Assert.NotNull(storage);
    }

    [Fact]
    public void TryCreate_keeps_local_disk_when_storage_is_not_configured()
    {
        Assert.Null(S3RecordFileStorage.TryCreate(new StorageOptions()));
    }

    private static StorageOptions PhotoOptions(string endpoint) => new()
    {
        PhotosBucket = "drbooking-doctor-photos",
        PhotosEndpoint = endpoint,
        PhotosAccessKeyId = "test-key",
        PhotosSecretAccessKey = "test-secret",
        PhotosRegion = "eu-central-003",
    };

    [Theory]
    [InlineData("http://127.0.0.1:9000", true)]
    [InlineData("http://[::1]:9000", true)]
    [InlineData("http://localhost:9000", true)]
    [InlineData("https://s3.eu-central-003.backblazeb2.com", true)]
    // Plain http to a public host is the TLS failure the rule exists to prevent, so only loopback may use it.
    [InlineData("http://example.com", false)]
    [InlineData("http://s3.eu-central-003.backblazeb2.com", false)]
    [InlineData("https://s3.eu-central-003.backblazeb2.com/patient-files", false)]
    public void The_shared_rule_accepts_https_and_loopback_http_only(string endpoint, bool usable)
    {
        Assert.Equal(usable, S3Endpoint.IsUsable(endpoint, out _));
    }

    [Fact]
    public void Both_storages_follow_the_one_rule()
    {
        // The patient-file storage used to carry a private copy of this rule, which drifted: the copy allowed loopback http
        // while the shared one did not. Both now call S3Endpoint, so the two must agree on every value.
        string[] endpoints =
        [
            "http://127.0.0.1:9000",
            "http://example.com",
            "https://s3.eu-central-003.backblazeb2.com",
            "https://s3.eu-central-003.backblazeb2.com/path",
            "https://s3.eu-central-003.backblazeb2.com ",
        ];

        foreach (var endpoint in endpoints)
        {
            var usable = S3Endpoint.IsUsable(endpoint, out _);
            Assert.Equal(usable, RecordStorageAccepts(endpoint));
            Assert.Equal(usable, PhotoStorageAccepts(endpoint));
        }
    }

    private static bool RecordStorageAccepts(string endpoint)
    {
        try
        {
            return S3RecordFileStorage.TryCreate(Options(endpoint)) is not null;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool PhotoStorageAccepts(string endpoint)
    {
        try
        {
            return S3PhotoStorage.TryCreate(PhotoOptions(endpoint)) is not null;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
