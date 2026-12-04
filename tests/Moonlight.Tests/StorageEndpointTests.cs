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
}
