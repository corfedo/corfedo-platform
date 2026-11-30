using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Corfedo.Runtime.Persistence.Storage;

/// <summary>
/// The namespace as a bucket and optional key prefix on an S3-compatible store (<see cref="S3Namespace"/>). Keys map to
/// <c>{prefix}/{key}</c>. Puts are create-only through <c>If-None-Match: *</c> and carry the SHA-256, which the store verifies and
/// returns on head. A bucket cannot disappear the way an unmounted directory does, so the identity marker and the versioning status
/// are checked by <see cref="VerifyAsync"/> instead of on every operation; a missing key is still confirmed against the marker before
/// it is reported absent. Keys that are not valid storage keys are not listed: neither the platform nor the engine writes them.
/// </summary>
public sealed class S3StorageDriver : IStorageDriver, IStorageNamespace
{
    private const int DeleteBatch = 1000;
    // Reserved for the store probe, which writes under the claim's identity: no owner area writes there, and the claim's configuration
    // ignores and removes what an interrupted probe of the same claim left.
    private const string ProbeRoot = ".corfedo-probe";
    private readonly IAmazonS3 _client;
    private readonly string _bucket, _prefix;
    private readonly Guid _identity;

    private S3StorageDriver(StorageOptions options, Guid identity, IAmazonS3 client)
    {
        _client = client;
        _bucket = options.S3.Bucket;
        _prefix = options.S3.Prefix;
        _identity = identity;
    }

    public static S3StorageDriver Create(StorageOptions options, Guid identity)
    {
        options.Validate();
        if (options.Driver != StorageDriver.S3)
            throw new ArgumentException("The S3 driver requires S3 storage settings.", nameof(options));
        return new(options, identity, Client(options.S3));
    }

    public async Task PutAsync(string key, Stream content, ReadOnlyMemory<byte> sha256, CancellationToken cancellationToken)
    {
        RequireKey(key);
        if (sha256.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("A put requires a SHA-256.", nameof(sha256));
        // A put states its length up front; a stream without one is staged in a private temporary file first.
        string? staged = null;
        var body = content;
        try
        {
            if (!content.CanSeek)
            {
                staged = Path.GetTempFileName();
                await using (var file = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                    await content.CopyToAsync(file, cancellationToken);
                body = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            }

            var size = body.Length - body.Position;
            if (await CreateAsync(Full(key), body, sha256.ToArray(), cancellationToken)) return;
            if (!await HoldsAsync(key, size, sha256, cancellationToken)) throw new StorageConflictException();
        }
        finally
        {
            if (staged is not null)
            {
                await body.DisposeAsync();
                File.Delete(staged);
            }
        }
    }

    public async Task<StoredObject?> HeadAsync(string key, CancellationToken cancellationToken)
    {
        RequireKey(key);
        if (await HeadObjectAsync(key, cancellationToken) is { } stored) return stored;
        // A head reports no error code, so a missing bucket also answers 404; the marker shows which it is.
        await VerifyMarkerAsync(cancellationToken);
        return null;
    }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        RequireKey(key);
        try
        {
            var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = Full(key) }, cancellationToken);
            return new ResponseStream(response);
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound && error.ErrorCode != "NoSuchBucket")
        {
            await VerifyMarkerAsync(cancellationToken);
            throw new StorageKeyNotFoundException();
        }
        catch (Exception error) when (Unreachable(error, cancellationToken))
        {
            throw Unavailable(error);
        }
    }

    public IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        if (!StorageKeys.ValidPrefix(prefix))
            throw new ArgumentException("Invalid storage prefix.", nameof(prefix));
        return List(prefix, cancellationToken);
    }

    public async Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys) RequireKey(key);
        foreach (var batch in keys.Distinct(StringComparer.Ordinal).Chunk(DeleteBatch))
            await DeleteBatchAsync(batch, cancellationToken);
    }

    public async Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        RequireKey(prefix);
        var batch = new List<string>(DeleteBatch);
        await foreach (var item in List(prefix + "/", cancellationToken))
        {
            batch.Add(item.Key);
            if (batch.Count < DeleteBatch) continue;
            await DeleteBatchAsync(batch, cancellationToken);
            batch.Clear();
        }

        if (batch.Count > 0) await DeleteBatchAsync(batch, cancellationToken);
    }

    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        await VerifyVersioningAsync(cancellationToken);
        await VerifyMarkerAsync(cancellationToken);
    }

    async Task<Guid?> IStorageNamespace.ReadMarkerAsync(CancellationToken cancellationToken)
    {
        await VerifyVersioningAsync(cancellationToken);
        return await ReadMarkerAsync(cancellationToken);
    }

    async Task<bool> IStorageNamespace.EmptyAsync(Guid? claim, CancellationToken cancellationToken)
    {
        // Every object under the prefix counts, whatever its key or size, except the marker and the claim's own probe residue.
        var residue = claim is { } identity ? Full(ProbeKeys(identity)) : null;
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = _prefix.Length == 0 ? "" : _prefix + "/" };
        while (true)
        {
            ListObjectsV2Response page;
            try
            {
                page = await _client.ListObjectsV2Async(request, cancellationToken);
            }
            catch (Exception error) when (Unreachable(error, cancellationToken))
            {
                throw Unavailable(error);
            }

            if ((page.S3Objects ?? []).Any(x => x.Key != Full(StorageKeys.RootIdentityMarker)
                && !(residue is not null && x.Key.StartsWith(residue, StringComparison.Ordinal))))
                return false;
            if (page.IsTruncated != true || string.IsNullOrEmpty(page.NextContinuationToken)) return true;
            request.ContinuationToken = page.NextContinuationToken;
        }
    }

    async Task<string?> IStorageNamespace.EnclosingMarkerAsync(CancellationToken cancellationToken)
    {
        var parts = _prefix.Length == 0 ? [] : _prefix.Split('/');
        for (var depth = parts.Length - 1; depth >= 0; depth--)
        {
            var parent = string.Join('/', parts[..depth]);
            var key = parent.Length == 0 ? StorageKeys.RootIdentityMarker : parent + "/" + StorageKeys.RootIdentityMarker;
            if (await ExistsAsync(key, cancellationToken))
                return parent.Length == 0 ? _bucket : _bucket + "/" + parent;
        }

        return null;
    }

    /// <summary>
    /// Probes the store: some stores ignore <c>If-None-Match</c> or checksums without an error, which would void the create-only marker.
    /// The probe writes under <c>.corfedo-probe/{claim}/</c>, outside every owner's prefix, and removes what it wrote and what an earlier
    /// interrupted probe of the same claim left.
    /// </summary>
    async Task IStorageNamespace.PrepareAsync(Guid claim, CancellationToken cancellationToken)
    {
        var root = ProbeKeys(claim);
        var residue = new List<string>();
        await foreach (var item in List(root, cancellationToken)) residue.Add(item.Key);
        foreach (var batch in residue.Chunk(DeleteBatch)) await DeleteBatchAsync(batch, cancellationToken);
        await ProbeAsync(root, cancellationToken);
    }

    Task IStorageNamespace.SyncMarkerAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static string ProbeKeys(Guid claim) => $"{ProbeRoot}/{claim:D}/";

    async Task IStorageNamespace.CreateMarkerAsync(Guid identity, CancellationToken cancellationToken)
    {
        var marker = StorageKeys.Marker(identity);
        await CreateAsync(Full(StorageKeys.RootIdentityMarker), new MemoryStream(marker), SHA256.HashData(marker), cancellationToken);
        var found = await ReadMarkerAsync(cancellationToken) ?? throw new IOException("The storage marker was not created.");
        if (found != identity) throw StorageKeys.Mismatch(found, identity);
    }

    public StorageVolume? Volume() => null;

    public void Dispose() => _client.Dispose();

    // True when the object was created; false when the key already holds an object.
    private async Task<bool> CreateAsync(string fullKey, Stream body, byte[] sha256, CancellationToken cancellationToken)
    {
        try
        {
            await _client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = _bucket,
                Key = fullKey,
                InputStream = body,
                AutoCloseStream = false,
                IfNoneMatch = "*",
                ChecksumSHA256 = Convert.ToBase64String(sha256),
                UseChunkEncoding = false
            }, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            return false;
        }
        catch (AmazonS3Exception error) when (error.ErrorCode is "BadDigest" or "XAmzContentChecksumMismatch")
        {
            throw new StorageIntegrityException();
        }
        catch (Exception error) when (Unreachable(error, cancellationToken))
        {
            throw Unavailable(error);
        }
    }

    // The object's metadata, or null on a 404, which a missing bucket also answers, or on a 403 for a key a listing does not show.
    private async Task<StoredObject?> HeadObjectAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            { BucketName = _bucket, Key = Full(key), ChecksumMode = ChecksumMode.ENABLED }, cancellationToken);
            return new() { Key = key, SizeBytes = response.ContentLength, Sha256 = Sha256Of(response.ChecksumSHA256) };
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.Forbidden)
        {
            if (!await ListedAsync(Full(key), cancellationToken)) return null;
            throw new IOException($"Shared storage refused a head of {key}, which exists; the storage credential needs Head on it.", error);
        }
        catch (Exception error) when (Unreachable(error, cancellationToken))
        {
            throw Unavailable(error);
        }
    }

    // Whether an object exists at the bucket key; a 403 is resolved by a listing of the key.
    private async Task<bool> ExistsAsync(string bucketKey, CancellationToken cancellationToken)
    {
        try
        {
            await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = bucketKey }, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.Forbidden)
        {
            return await ListedAsync(bucketKey, cancellationToken);
        }
        catch (Exception error) when (Unreachable(error, cancellationToken))
        {
            throw Unavailable(error);
        }
    }

    // Whether the key holds an object of this size and SHA-256; an object stored without a checksum is read and hashed.
    private async Task<bool> HoldsAsync(string key, long size, ReadOnlyMemory<byte> sha256, CancellationToken cancellationToken)
    {
        if (await HeadAsync(key, cancellationToken) is not { } stored || stored.SizeBytes != size)
            return false;
        if (stored.Sha256 is { } recorded)
            return CryptographicOperations.FixedTimeEquals(recorded, sha256.Span);
        await using var stream = await OpenReadAsync(key, cancellationToken);
        return CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(stream, cancellationToken), sha256.Span);
    }

    private async IAsyncEnumerable<StoredObject> List(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = _prefix.Length == 0 ? prefix : _prefix + "/" + prefix };
        while (true)
        {
            ListObjectsV2Response page;
            try
            {
                page = await _client.ListObjectsV2Async(request, cancellationToken);
            }
            catch (Exception error) when (Unreachable(error, cancellationToken))
            {
                throw Unavailable(error);
            }

            foreach (var item in page.S3Objects ?? [])
                if (Relative(item.Key) is { } key)
                    yield return new() { Key = key, SizeBytes = item.Size ?? 0 };
            if (page.IsTruncated != true || string.IsNullOrEmpty(page.NextContinuationToken)) yield break;
            request.ContinuationToken = page.NextContinuationToken;
        }
    }

    private async Task DeleteBatchAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.DeleteObjectsAsync(new DeleteObjectsRequest
            { BucketName = _bucket, Quiet = true, Objects = keys.Select(key => new KeyVersion { Key = Full(key) }).ToList() }, cancellationToken);
            if (response.DeleteErrors is { Count: > 0 } errors) throw PartialDelete(errors, keys.Count);
        }
        catch (DeleteObjectsException error)
        {
            throw PartialDelete(error.Response?.DeleteErrors ?? [], keys.Count);
        }
        catch (Exception error) when (Unreachable(error, cancellationToken))
        {
            throw Unavailable(error);
        }
    }

    private static IOException PartialDelete(IReadOnlyList<DeleteError> errors, int count) =>
        new($"Shared storage did not delete {errors.Count} of {count} keys{(errors.Count > 0 ? $" ({errors[0].Code})" : "")}.");

    private async Task VerifyVersioningAsync(CancellationToken cancellationToken)
    {
        VersionStatus? status;
        try
        {
            var versioning = await _client.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = _bucket }, cancellationToken);
            status = versioning.VersioningConfig?.Status;
        }
        // A store without versioning support cannot have it enabled.
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotImplemented)
        {
            status = null;
        }
        catch (AmazonS3Exception error) when (error.ErrorCode == "NoSuchBucket")
        {
            throw new IOException("The storage bucket does not exist.", error);
        }
        catch (Exception error) when (Unreachable(error, cancellationToken))
        {
            throw Unavailable(error);
        }

        if (status == VersionStatus.Enabled || status == VersionStatus.Suspended)
            throw new IOException("The storage bucket has had versioning enabled; deleted objects would stay stored. Use a bucket that never had versioning.");
    }

    private async Task VerifyMarkerAsync(CancellationToken cancellationToken)
    {
        if (_identity == Guid.Empty)
            throw new IOException("Shared storage is not configured; run artifact-storage configure.");
        var found = await ReadMarkerAsync(cancellationToken) ?? throw new IOException("Storage root identity is unavailable.");
        if (found != _identity) throw StorageKeys.Mismatch(found, _identity);
    }

    // The identity the marker holds, or null when the bucket exists without a marker under the prefix.
    private async Task<Guid?> ReadMarkerAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = Full(StorageKeys.RootIdentityMarker) }, cancellationToken);
            var value = new byte[37];
            var read = 0;
            while (read < value.Length && await response.ResponseStream.ReadAsync(value.AsMemory(read), cancellationToken) is var count and > 0)
                read += count;
            return StorageKeys.ParseMarker(value.AsSpan(0, read));
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            if (error.ErrorCode == "NoSuchKey") return null;
            throw new IOException(error.ErrorCode == "NoSuchBucket" ? "The storage bucket does not exist." : "Storage root identity is unavailable.", error);
        }
        // S3 answers 403 for a missing key to a caller that may not list it there; a listing of the prefix shows whether it exists.
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.Forbidden)
        {
            if (!await ListedAsync(Full(StorageKeys.RootIdentityMarker), cancellationToken)) return null;
            throw new IOException("Shared storage refused reading the storage marker, which exists; the storage credential needs Get on it.", error);
        }
        catch (Exception error) when (Unreachable(error, cancellationToken))
        {
            throw Unavailable(error);
        }
    }

    // Whether an authorised listing of the bucket key shows it: S3 answers 403 for a missing key to a caller that may not list it.
    private async Task<bool> ListedAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var page = await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket, Prefix = key, MaxKeys = 1 }, cancellationToken);
            return (page.S3Objects ?? []).Any(x => x.Key == key);
        }
        catch (Exception error) when (Unreachable(error, cancellationToken))
        {
            throw Unavailable(error);
        }
    }

    // Checks the guarantees the driver contract relies on; some stores ignore If-None-Match or checksums without an error.
    private async Task ProbeAsync(string root, CancellationToken cancellationToken)
    {
        var key = $"{root}{Guid.NewGuid():N}";
        var corrupt = $"{root}{Guid.NewGuid():N}";
        byte[] first = RandomNumberGenerator.GetBytes(64), second = RandomNumberGenerator.GetBytes(64);
        try
        {
            // Conditional creates: a new key is stored, an existing one is kept.
            if (!await CreateAsync(Full(key), new MemoryStream(first), SHA256.HashData(first), cancellationToken))
                throw Refused("a new key reported as existing");
            if (await CreateAsync(Full(key), new MemoryStream(second), SHA256.HashData(second), cancellationToken))
                throw Refused("a conditional create (If-None-Match: *) replaced an existing object");

            // Checksums: a put with a wrong SHA-256 is refused, and a head returns the stored one.
            var stored = false;
            try
            {
                stored = await CreateAsync(Full(corrupt), new MemoryStream(first), SHA256.HashData(second), cancellationToken);
            }
            catch (StorageIntegrityException) { }
            catch (IOException error) when (error.InnerException is AmazonS3Exception { StatusCode: HttpStatusCode.BadRequest }) { }

            if (stored)
                throw Refused("a put with a wrong SHA-256 was stored");
            if (await HeadObjectAsync(key, cancellationToken) is not { SizeBytes: 64, Sha256: { } recorded }
                || !recorded.AsSpan().SequenceEqual(SHA256.HashData(first)))
                throw Refused("a head returned no SHA-256 of the stored object");

            // Listing and batch delete.
            var listed = false;
            await foreach (var item in List(root, cancellationToken))
                listed |= item.Key == key;
            if (!listed)
                throw Refused("a listing omitted a stored key");

            await DeleteAsync([key], cancellationToken);
            if (await HeadObjectAsync(key, cancellationToken) is not null)
                throw Refused("a batch delete left the key stored");
        }
        finally
        {
            try
            {
                await DeleteBatchAsync([key, corrupt], CancellationToken.None);
            }
            catch (IOException) { }
        }
    }

    private static InvalidOperationException Refused(string observation) =>
        new($"The S3 store does not provide the guarantees shared storage requires: {observation}.");

    private string Full(string key) => _prefix.Length == 0 ? key : _prefix + "/" + key;

    // The namespace key of a listed object; null for the marker and for keys outside the prefix or the key rules.
    private string? Relative(string? fullKey)
    {
        if (fullKey is null) return null;
        var key = _prefix.Length == 0 ? fullKey
            : fullKey.StartsWith(_prefix + "/", StringComparison.Ordinal) ? fullKey[(_prefix.Length + 1)..] : null;
        return key is not null && StorageKeys.Valid(key) ? key : null;
    }

    private static byte[]? Sha256Of(string? checksum)
    {
        // A multipart object carries a checksum of part checksums ("…-N"), which is not the object's SHA-256.
        if (checksum is null || checksum.Contains('-', StringComparison.Ordinal)) return null;
        var bytes = new byte[SHA256.HashSizeInBytes];
        return Convert.TryFromBase64String(checksum, bytes, out var written) && written == bytes.Length ? bytes : null;
    }

    private static void RequireKey(string key)
    {
        if (!StorageKeys.Valid(key)) throw new ArgumentException("Invalid storage key.", nameof(key));
    }

    private static bool Unreachable(Exception error, CancellationToken cancellationToken) =>
        error is AmazonServiceException or AmazonClientException or HttpRequestException
        || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static IOException Unavailable(Exception error) => new(error switch
    {
        AmazonServiceException service => $"Shared storage refused the request ({(int)service.StatusCode} {service.ErrorCode}).",
        OperationCanceledException => "Shared storage did not answer in time.",
        _ => "Shared storage is unreachable."
    }, error);

    /// <summary>
    /// The endpoint the client of <paramref name="settings"/> sends requests to, without a bucket: the service URL, an endpoint the AWS
    /// environment configures (such as <c>AWS_ENDPOINT_URL_S3</c>), or the region's endpoint.
    /// </summary>
    public static string Endpoint(S3Namespace settings)
    {
        using var client = new AmazonS3Client(new AnonymousAWSCredentials(), Config(settings));
        return client.DetermineServiceOperationEndpoint(new ListBucketsRequest()).URL.TrimEnd('/');
    }

    private static AmazonS3Client Client(S3Namespace settings)
    {
        var config = Config(settings);
        return settings.CredentialsFile is { } file ? new AmazonS3Client(Credentials(file), config) : new AmazonS3Client(config);
    }

    private static AmazonS3Config Config(S3Namespace settings)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.ForcePathStyle,
            // Puts carry the SHA-256 the platform computed; the client adds no checksum of its own, which some stores refuse.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        };
        if (settings.ServiceUrl is { } url)
        {
            config.ServiceURL = url;
            config.AuthenticationRegion = settings.Region;
        }
        else config.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
        return config;
    }

    private static AWSCredentials Credentials(string path)
    {
        var file = JsonSerializer.Deserialize<CredentialsFile>(File.ReadAllText(path), CredentialsJson)
            ?? throw new InvalidOperationException("The S3 credentials file is empty.");
        if (string.IsNullOrEmpty(file.AccessKey) || string.IsNullOrEmpty(file.SecretKey))
            throw new InvalidOperationException("The S3 credentials file requires access_key and secret_key.");
        return file.SessionToken is { Length: > 0 } token ? new SessionAWSCredentials(file.AccessKey, file.SecretKey, token)
            : new BasicAWSCredentials(file.AccessKey, file.SecretKey);
    }

    private static readonly JsonSerializerOptions CredentialsJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private sealed record CredentialsFile
    {
        [JsonPropertyName("access_key")] public string AccessKey { get; init; } = "";
        [JsonPropertyName("secret_key")] public string SecretKey { get; init; } = "";
        [JsonPropertyName("session_token")] public string? SessionToken { get; init; }
    }

    // Disposes the response with its content stream.
    private sealed class ResponseStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) response.Dispose();
            base.Dispose(disposing);
        }
    }
}
