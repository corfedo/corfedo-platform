using System.Text;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Configuration;

namespace Corfedo.Runtime.Persistence.Storage;

[JsonConverter(typeof(JsonStringEnumConverter<StorageDriver>))]
public enum StorageDriver { Disk, S3 }

/// <summary>
/// The installation's shared storage (<c>Storage</c>): one namespace that holds engine artifacts under <c>attempts/</c>. Every platform
/// and engine process that reads or writes it is configured with the same namespace. The namespace's <c>.corfedo-root-id</c> marker
/// holds the installation's storage identity, which <c>artifact-storage configure</c> generates and stores in the database
/// (<see cref="SharedStorageIdentity"/>), so a process never uses a different directory or bucket by mistake.
/// </summary>
public sealed record StorageOptions : ISettings
{
    public static string Section => "Storage";

    public StorageDriver Driver { get; init; } = StorageDriver.Disk;
    public DiskNamespace Disk { get; init; } = new();
    public S3Namespace S3 { get; init; } = new();

    /// <summary>Whether the namespace is a directory on a filesystem, whose size and free space can be read.</summary>
    public bool OnFilesystem() => Driver == StorageDriver.Disk;

    /// <summary>
    /// The target a storage identity is claimed for: the disk root, or the endpoint the S3 client uses (the service URL, an endpoint the AWS
    /// environment configures, or the region's endpoint), the bucket and the prefix.
    /// </summary>
    public StorageTarget Target() => Driver == StorageDriver.Disk
        ? new() { Driver = StorageDriver.Disk, Location = Path.TrimEndingDirectorySeparator(Disk.Root) }
        : new() { Driver = StorageDriver.S3, Endpoint = S3StorageDriver.Endpoint(S3), Location = S3.Bucket, Prefix = S3.Prefix };

    public void Validate()
    {
        switch (Driver)
        {
            case StorageDriver.Disk:
                if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
                    throw new PlatformNotSupportedException("Disk storage requires Linux or macOS.");
                if (!Path.IsPathFullyQualified(Disk.Root))
                    throw new InvalidOperationException("Disk storage requires an absolute root.");
                break;
            case StorageDriver.S3:
                S3.Validate();
                break;
            default:
                throw new InvalidOperationException("Storage requires the Disk or S3 driver.");
        }
    }
}

/// <summary>
/// Where a namespace is, as a storage claim records it: <see cref="Endpoint"/> only on S3, <see cref="Location"/> the disk root or the
/// bucket, <see cref="Prefix"/> the S3 key prefix or empty.
/// </summary>
public sealed record StorageTarget
{
    public required StorageDriver Driver { get; init; }
    public string? Endpoint { get; init; }
    public required string Location { get; init; }
    public string Prefix { get; init; } = "";

    public override string ToString() => Driver == StorageDriver.Disk ? $"disk storage at {Location}"
        : $"S3 bucket {Location}{(Prefix.Length == 0 ? "" : $", prefix {Prefix},")} at {Endpoint}";
}

/// <summary>A directory that holds the namespace (<c>Storage:Disk</c>), with the identity marker at its root.</summary>
public sealed record DiskNamespace
{
    public string Root { get; init; } = "";
}

/// <summary>
/// A bucket and optional key prefix on an S3-compatible service (<c>Storage:S3</c>). Without <see cref="ServiceUrl"/> the AWS endpoint of
/// <see cref="Region"/> is used. Without <see cref="CredentialsFile"/> credentials come from the default AWS credential chain; the file is
/// JSON with <c>access_key</c>, <c>secret_key</c> and an optional <c>session_token</c>, the engine's format.
/// </summary>
public sealed record S3Namespace
{
    public string Bucket { get; init; } = "";
    public string Prefix { get; init; } = "";
    public string? ServiceUrl { get; init; }
    public string Region { get; init; } = "";
    public bool ForcePathStyle { get; init; }
    public string? CredentialsFile { get; init; }

    public void Validate()
    {
        if (!ValidBucket(Bucket))
            throw new InvalidOperationException("S3 storage requires a valid bucket name.");
        if (Region.Length is 0 or > 64 || Region.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))
            throw new InvalidOperationException("S3 storage requires a region.");
        if (Prefix.Length > 0 && (Prefix.EndsWith('/') || !StorageKeys.Valid(Prefix) || Encoding.UTF8.GetByteCount(Prefix) > 512))
            throw new InvalidOperationException("The S3 storage prefix must be a valid key of at most 512 bytes without a trailing slash.");
        if (ServiceUrl is not null && (!Uri.TryCreate(ServiceUrl, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http")
            || url.Query.Length > 0 || url.Fragment.Length > 0 || url.UserInfo.Length > 0))
            throw new InvalidOperationException("The S3 service URL must be an absolute http or https URL without credentials, query or fragment.");
        if (CredentialsFile is not null && !Path.IsPathFullyQualified(CredentialsFile))
            throw new InvalidOperationException("The S3 credentials file must be an absolute path.");
    }

    private static bool ValidBucket(string value) => value.Length is >= 3 and <= 63
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-')
        && char.IsAsciiLetterOrDigit(value[0]) && char.IsAsciiLetterOrDigit(value[^1]) && !value.Contains("..", StringComparison.Ordinal);
}
