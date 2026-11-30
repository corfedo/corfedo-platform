using System.Text;

namespace Corfedo.Runtime.Persistence.Storage;

/// <summary>
/// The installation's shared storage namespace: immutable objects under slash-separated keys. Each owner area keeps to its own
/// prefix. An unavailable namespace is an <see cref="IOException"/>, never an absent key. A driver is bound to the storage identity
/// its namespace's marker must hold. Drivers whose namespace can vanish without an error (an unmounted directory) verify the marker
/// on every operation; the others verify it in <see cref="VerifyAsync"/>. A marker that holds another identity is a
/// <see cref="StorageIdentityMismatchException"/>.
/// </summary>
public interface IStorageDriver : IDisposable
{
    /// <summary>
    /// Checks that the reached namespace holds the identity marker and is usable as shared storage; an <see cref="IOException"/> names
    /// what is wrong.
    /// </summary>
    Task VerifyAsync(CancellationToken cancellationToken);

    /// <summary>The size and free space of the filesystem that holds the namespace, or null when it is not a filesystem.</summary>
    StorageVolume? Volume();

    /// <summary>
    /// Stores <paramref name="content"/> under <paramref name="key"/> if no object exists there. The driver hashes the bytes while
    /// writing and refuses them with <see cref="StorageIntegrityException"/> unless they match <paramref name="sha256"/>. An existing
    /// object with the same size and SHA-256 is a success; a different one is a <see cref="StorageConflictException"/>.
    /// </summary>
    Task PutAsync(string key, Stream content, ReadOnlyMemory<byte> sha256, CancellationToken cancellationToken);

    /// <summary>The object's metadata, or null when the key holds no object.</summary>
    Task<StoredObject?> HeadAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the object for one forward read; the caller verifies size and hash. A key that holds no object is a
    /// <see cref="StorageKeyNotFoundException"/>.
    /// </summary>
    Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Every entry whose key starts with <paramref name="prefix"/>, in no particular order. Entries that are not objects, such as
    /// symbolic links on disk, are listed with size 0 so that their owner can delete them.
    /// </summary>
    IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>Deletes the entries at <paramref name="keys"/>; a missing key is already deleted.</summary>
    Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>Deletes every entry under <c><paramref name="prefix"/>/</c>; an empty prefix is already deleted.</summary>
    Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken);
}

/// <summary>Creates the driver of the configured shared storage, bound to the storage identity its marker must hold.</summary>
public static class StorageDrivers
{
    public static IStorageDriver Create(StorageOptions options, Guid identity)
    {
        if (identity == Guid.Empty)
            throw new ArgumentException("A storage driver requires the storage identity.", nameof(identity));
        return Unbound(options, identity);
    }

    // A driver without an identity, which only inspects and marks the namespace; every storage operation fails.
    internal static IStorageDriver Unbound(StorageOptions options, Guid identity = default) => options.Driver switch
    {
        StorageDriver.Disk => new DiskStorageDriver(options, identity),
        StorageDriver.S3 => S3StorageDriver.Create(options, identity),
        _ => throw new InvalidOperationException("Storage requires the Disk or S3 driver.")
    };
}

/// <summary>
/// The namespace's root marker operations, which <c>artifact-storage configure</c> uses before the namespace is bound
/// (<see cref="SharedStorageIdentity"/>).
/// </summary>
internal interface IStorageNamespace
{
    /// <summary>The identity the marker holds, or null when the reachable namespace affirmatively has no marker.</summary>
    Task<Guid?> ReadMarkerAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Whether the namespace holds no entry at all, zero-byte objects included, apart from the marker, what a stopped marker write leaves
    /// and what a stopped store probe of <paramref name="claim"/> leaves.
    /// </summary>
    Task<bool> EmptyAsync(Guid? claim, CancellationToken cancellationToken);

    /// <summary>
    /// Where a marker lies above the namespace (an ancestor directory or a parent prefix), or null; a namespace inside another one would be
    /// swept by its owner.
    /// </summary>
    Task<string?> EnclosingMarkerAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Checks that the store provides the guarantees of the driver contract before the marker of <paramref name="claim"/> is written,
    /// removing what an earlier stopped check of the same claim left.
    /// </summary>
    Task PrepareAsync(Guid claim, CancellationToken cancellationToken);

    /// <summary>Makes an existing marker durable without writing it: on disk the root is flushed.</summary>
    Task SyncMarkerAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Creates the marker with <paramref name="identity"/> without replacing an existing one and makes it durable; an equal marker that a
    /// concurrent writer published is a success, a different one a <see cref="StorageIdentityMismatchException"/>.
    /// </summary>
    Task CreateMarkerAsync(Guid identity, CancellationToken cancellationToken);
}

public sealed record StoredObject
{
    public required string Key { get; init; }
    public required long SizeBytes { get; init; }
    /// <summary>The SHA-256 the store recorded for the object, from a head of a driver whose store keeps one; otherwise null.</summary>
    public byte[]? Sha256 { get; init; }
}

/// <summary>Size and free space of the filesystem that holds a namespace.</summary>
public sealed record StorageVolume
{
    public required long TotalBytes { get; init; }
    public required long AvailableBytes { get; init; }
}

public sealed class StorageKeyNotFoundException() : IOException("The storage key holds no object.");
public sealed class StorageIntegrityException() : Exception("The stored bytes differ from their declared SHA-256.");
public sealed class StorageConflictException() : Exception("The storage key holds a different object.");

/// <summary>The namespace's marker holds another identity than the one the driver is bound to, or is not a storage identity.</summary>
public sealed class StorageIdentityMismatchException(string message) : IOException(message);

/// <summary>
/// Key rules every driver accepts: non-empty slash-separated segments other than <c>.</c> and <c>..</c>, at most 4,096 UTF-8 bytes,
/// no control characters, backslashes or colons, and not the disk root identity marker.
/// </summary>
public static class StorageKeys
{
    public const string RootIdentityMarker = ".corfedo-root-id";

    /// <summary>The marker's content: the identity as a lowercase canonical GUID, 36 ASCII bytes without a newline.</summary>
    public static byte[] Marker(Guid identity) => Encoding.ASCII.GetBytes(identity.ToString("D"));

    /// <summary>The identity a marker holds; anything other than a canonical GUID is a <see cref="StorageIdentityMismatchException"/>.</summary>
    public static Guid ParseMarker(ReadOnlySpan<byte> content)
    {
        var value = Encoding.ASCII.GetString(content);
        return content.Length == 36 && Guid.TryParseExact(value, "D", out var identity) && identity != Guid.Empty && identity.ToString("D") == value
            ? identity
            : throw new StorageIdentityMismatchException($"The storage marker {RootIdentityMarker} does not hold a storage identity.");
    }

    /// <summary>The mismatch of a marker that holds <paramref name="found"/> where <paramref name="expected"/> was required.</summary>
    public static StorageIdentityMismatchException Mismatch(Guid found, Guid expected) =>
        new($"The storage marker holds the identity {found:D}, not this installation's storage identity {expected:D}.");

    public static bool Valid(string value) => value.Length > 0 && Encoding.UTF8.GetByteCount(value) <= 4096
        && !value.Any(c => char.IsControl(c) || c is '\\' or ':') && value != RootIdentityMarker
        && value.Split('/').All(x => x.Length > 0 && x is not "." and not "..");

    /// <summary>A listing prefix: empty, or a valid key optionally followed by one slash.</summary>
    public static bool ValidPrefix(string value) => value.Length == 0 || Valid(value.EndsWith('/') ? value[..^1] : value);
}
