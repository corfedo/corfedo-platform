using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using Corfedo.Runtime.Persistence.Storage;
using Corfedo.Testing.Containers;

namespace Corfedo.Runtime.Tests.Persistence.Storage;

/// <summary>The S3 driver against a real S3-compatible server (Silo by default; see <see cref="S3TestServer"/>).</summary>
public sealed class S3StorageDriverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(S3TestServer Server, StorageOptions Options, S3StorageDriver Driver)> InitializedAsync(string prefix = "")
    {
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync(prefix: prefix);
        var identity = Guid.NewGuid();
        await server.MarkAsync(options, identity);
        return (server, options, S3StorageDriver.Create(options, identity));
    }

    private static Task PutAsync(IStorageDriver driver, string key, byte[] bytes) => driver.PutAsync(key, new MemoryStream(bytes), SHA256.HashData(bytes), Ct);

    private static async Task<byte[]> ReadAsync(IStorageDriver driver, string key)
    {
        await using var stream = await driver.OpenReadAsync(key, Ct);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }

    [Fact]
    public async Task Objects_round_trip_under_the_prefix_with_their_stored_checksum()
    {
        var (server, options, driver) = await InitializedAsync("installations/a");
        using var _ = driver;
        var bytes = RandomNumberGenerator.GetBytes(70_000);
        await PutAsync(driver, "attempts/t/r/b/1/n/shard-0", bytes);

        var head = await driver.HeadAsync("attempts/t/r/b/1/n/shard-0", Ct);
        Assert.Equal(70_000L, head!.SizeBytes);
        Assert.Equal(SHA256.HashData(bytes), head.Sha256);
        Assert.Equal(bytes, await ReadAsync(driver, "attempts/t/r/b/1/n/shard-0"));
        // The store holds the object under the prefix; the namespace lists it without the prefix and without the marker.
        Assert.NotNull(await server.Admin.GetObjectMetadataAsync(options.S3.Bucket, "installations/a/attempts/t/r/b/1/n/shard-0", Ct));
        var listed = await driver.ListAsync("", Ct).ToListAsync(Ct);
        Assert.Equal(["attempts/t/r/b/1/n/shard-0"], listed.Select(x => x.Key));
        Assert.Equal(70_000L, listed.Single().SizeBytes);
        Assert.Null(driver.Volume());
    }

    [Fact]
    public async Task A_put_is_create_only_and_the_store_verifies_its_SHA_256()
    {
        var (_, _, driver) = await InitializedAsync();
        using var _ = driver;
        var bytes = RandomNumberGenerator.GetBytes(1024);
        await PutAsync(driver, "content/k", bytes);
        // The same bytes again are a success; other bytes under the key are a conflict and leave the object unchanged.
        await PutAsync(driver, "content/k", bytes);
        await Assert.ThrowsAsync<StorageConflictException>(() => PutAsync(driver, "content/k", RandomNumberGenerator.GetBytes(1024)));
        Assert.Equal(bytes, await ReadAsync(driver, "content/k"));

        await Assert.ThrowsAsync<StorageIntegrityException>(() =>
            driver.PutAsync("content/wrong", new MemoryStream(bytes), SHA256.HashData(RandomNumberGenerator.GetBytes(8)), Ct));
        Assert.Null(await driver.HeadAsync("content/wrong", Ct));
    }

    [Fact]
    public async Task A_stream_without_a_length_is_stored_whole()
    {
        var (_, _, driver) = await InitializedAsync();
        using var _ = driver;
        var bytes = RandomNumberGenerator.GetBytes(300_000);
        await driver.PutAsync("content/streamed", new ForwardOnlyStream(bytes), SHA256.HashData(bytes), Ct);
        Assert.Equal(bytes, await ReadAsync(driver, "content/streamed"));
    }

    [Fact]
    public async Task Listing_and_prefix_deletion_cover_more_than_one_page_and_batch()
    {
        var (_, _, driver) = await InitializedAsync("p");
        using var _ = driver;
        var one = new byte[] { 1 };
        await Parallel.ForEachAsync(Enumerable.Range(0, 1005), new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Ct },
            async (i, ct) => await driver.PutAsync($"attempts/a/{i:D4}", new MemoryStream(one), SHA256.HashData(one), ct));
        await PutAsync(driver, "attempts/ab/kept", one);

        Assert.Equal(1005, await driver.ListAsync("attempts/a/", Ct).CountAsync(Ct));
        await driver.DeletePrefixAsync("attempts/a", Ct);
        Assert.Equal(["attempts/ab/kept"], await driver.ListAsync("attempts/", Ct).Select(x => x.Key).ToListAsync(Ct));
        // Deleting missing keys and an empty prefix succeeds.
        await driver.DeleteAsync(["attempts/a/0001", "attempts/ab/kept"], Ct);
        await driver.DeletePrefixAsync("attempts/none", Ct);
        Assert.Empty(await driver.ListAsync("attempts/", Ct).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_missing_key_is_absent_only_while_the_namespace_is_reachable()
    {
        var (server, options, driver) = await InitializedAsync();
        using var _ = driver;
        Assert.Null(await driver.HeadAsync("content/none", Ct));
        await Assert.ThrowsAsync<StorageKeyNotFoundException>(() => driver.OpenReadAsync("content/none", Ct));

        await server.Admin.DeleteObjectAsync(options.S3.Bucket, StorageKeys.RootIdentityMarker, Ct);
        var head = await Assert.ThrowsAsync<IOException>(() => driver.HeadAsync("content/none", Ct));
        Assert.Contains("identity is unavailable", head.Message);
        await Assert.ThrowsAsync<IOException>(() => driver.OpenReadAsync("content/none", Ct));
        await Assert.ThrowsAsync<IOException>(() => driver.VerifyAsync(Ct));
    }

    [Fact]
    public async Task Verification_requires_the_marker_of_the_bound_identity_and_another_prefix_is_another_namespace()
    {
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync(prefix: "installation");
        var identity = Guid.NewGuid();
        using var driver = S3StorageDriver.Create(options, identity);
        Assert.Contains("identity is unavailable", (await Assert.ThrowsAsync<IOException>(() => driver.VerifyAsync(Ct))).Message);
        await server.MarkAsync(options, identity);
        await driver.VerifyAsync(Ct);
        // The namespace lists no marker.
        Assert.Empty(await driver.ListAsync("", Ct).ToListAsync(Ct));

        using var other = S3StorageDriver.Create(options, Guid.NewGuid());
        Assert.Contains(identity.ToString("D"), (await Assert.ThrowsAsync<StorageIdentityMismatchException>(() => other.VerifyAsync(Ct))).Message);
        // Another prefix of the same bucket is another namespace.
        var siblingOptions = options with { S3 = options.S3 with { Prefix = "other" } };
        var siblingIdentity = Guid.NewGuid();
        await server.MarkAsync(siblingOptions, siblingIdentity);
        using var sibling = S3StorageDriver.Create(siblingOptions, siblingIdentity);
        await sibling.VerifyAsync(Ct);
        Assert.Empty(await sibling.ListAsync("", Ct).ToListAsync(Ct));
        // A marker that holds no canonical storage identity is refused like another identity.
        await server.Admin.PutObjectAsync(new PutObjectRequest { BucketName = options.S3.Bucket, Key = "installation/" + StorageKeys.RootIdentityMarker,
            ContentBody = identity.ToString("D") + "\n" }, Ct);
        await Assert.ThrowsAsync<StorageIdentityMismatchException>(() => driver.VerifyAsync(Ct));
    }

    [Fact]
    public async Task A_bucket_that_had_versioning_enabled_is_refused()
    {
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync();
        var identity = Guid.NewGuid();
        await server.MarkAsync(options, identity);
        using var driver = S3StorageDriver.Create(options, identity);
        await driver.VerifyAsync(Ct);
        await server.Admin.PutBucketVersioningAsync(new PutBucketVersioningRequest
        { BucketName = options.S3.Bucket, VersioningConfig = new() { Status = VersionStatus.Enabled } }, Ct);
        Assert.Contains("versioning", (await Assert.ThrowsAsync<IOException>(() => driver.VerifyAsync(Ct))).Message);
        await server.Admin.PutBucketVersioningAsync(new PutBucketVersioningRequest
        { BucketName = options.S3.Bucket, VersioningConfig = new() { Status = VersionStatus.Suspended } }, Ct);
        await Assert.ThrowsAsync<IOException>(() => driver.VerifyAsync(Ct));
    }

    [Fact]
    public async Task An_unreachable_store_or_a_missing_bucket_is_unavailable_never_absent()
    {
        var server = await S3TestServer.GetAsync();
        var missing = server.Options("corfedo-test-missing-" + Guid.NewGuid().ToString("N")[..8]);
        using var absent = S3StorageDriver.Create(missing, Guid.NewGuid());
        Assert.Contains("bucket does not exist", (await Assert.ThrowsAsync<IOException>(() => absent.VerifyAsync(Ct))).Message);
        await Assert.ThrowsAsync<IOException>(() => absent.HeadAsync("content/k", Ct));
        await Assert.ThrowsAsync<IOException>(() => absent.OpenReadAsync("content/k", Ct));
        await Assert.ThrowsAsync<IOException>(() => absent.ListAsync("", Ct).ToListAsync(Ct).AsTask());

        // Nothing listens on the discard port.
        using var closed = S3StorageDriver.Create(missing with { S3 = missing.S3 with { ServiceUrl = "http://127.0.0.1:9" } }, Guid.NewGuid());
        await Assert.ThrowsAsync<IOException>(() => closed.HeadAsync("content/k", Ct));
    }

    [Fact]
    public async Task Settings_are_validated_and_credentials_come_from_the_engine_format()
    {
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync();
        var identity = Guid.NewGuid();
        await server.MarkAsync(options, identity);
        Assert.Throws<InvalidOperationException>(() => (options with { S3 = options.S3 with { Bucket = "Bad_Bucket" } }).Validate());
        Assert.Throws<InvalidOperationException>(() => (options with { S3 = options.S3 with { Prefix = "trailing/" } }).Validate());
        Assert.Throws<InvalidOperationException>(() => (options with { S3 = options.S3 with { Region = "" } }).Validate());
        Assert.Throws<InvalidOperationException>(() => (options with { S3 = options.S3 with { ServiceUrl = "ftp://store" } }).Validate());
        Assert.Throws<InvalidOperationException>(() => (options with { S3 = options.S3 with { CredentialsFile = "relative.json" } }).Validate());

        var file = Path.Combine(Path.GetTempPath(), $"corfedo-s3-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(file, $$"""{"access_key":"{{server.AccessKey}}","secret_key":"{{server.SecretKey}}","session_token":null}""", Ct);
            using (var driver = S3StorageDriver.Create(options with { S3 = options.S3 with { CredentialsFile = file } }, identity))
                await driver.VerifyAsync(Ct);
            await File.WriteAllTextAsync(file, """{"access_key":"a","secret_key":"b","region":"x"}""", Ct);
            Assert.ThrowsAny<Exception>(() => S3StorageDriver.Create(options with { S3 = options.S3 with { CredentialsFile = file } }, identity));
            await File.WriteAllTextAsync(file, $$"""{"access_key":"{{server.AccessKey}}","secret_key":"wrong"}""", Ct);
            using var refused = S3StorageDriver.Create(options with { S3 = options.S3 with { CredentialsFile = file } }, identity);
            Assert.IsType<AmazonS3Exception>((await Assert.ThrowsAsync<IOException>(() => refused.VerifyAsync(Ct))).InnerException);
        }
        finally { File.Delete(file); }
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(Math.Min(count, 7000), bytes.Length - _position);
            Array.Copy(bytes, _position, buffer, offset, read);
            _position += read;
            return read;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
