using Corfedo.Contracts.Configuration;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Runtime.Persistence.Storage;

namespace Corfedo.Features.Indexing.Artifacts;

/// <summary>
/// Engine artifacts in the shared storage namespace (<see cref="StorageOptions"/>): the engine's name for that storage in artifact
/// locations, and the build cap.
/// </summary>
public sealed record EngineArtifactStorageOptions : ISettings
{
    public static string Section => "Indexing:Artifacts";

    /// <summary>The engine's name for the shared storage namespace in artifact locations.</summary>
    public string Backend { get; init; } = "shared";
    public long MaximumBuildBytes { get; init; } = 16L * 1024 * 1024 * 1024;

    public void Validate()
    {
        if (!ValidBackend(Backend) || MaximumBuildBytes < EngineArtifactFormat.MaximumArtifactBytes)
            throw new InvalidOperationException("Engine artifact storage requires a valid backend name and a valid build cap.");
    }
    private static bool ValidBackend(string value) => value.Length is > 0 and <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}

public sealed record ValidatedEngineArtifacts
{
    public required BuildManifest Manifest { get; init; }
    public required ArtifactReference ManifestReference { get; init; }
    public required IReadOnlyList<ArtifactReference> Artifacts { get; init; }
}

/// <summary>
/// Accepts worker output in place. The manifest is read and validated; every other artifact is checked by its existence, its size and,
/// where the store records one, its SHA-256, because search nodes verify contents when they load a build.
/// </summary>
public sealed class EngineArtifactStorage
{
    private readonly EngineArtifactStorageOptions _options;
    private readonly IStorageDriver _driver;
    private readonly SemaphoreSlim _validationSlots = new(2);
    public EngineArtifactStorage(EngineArtifactStorageOptions options, IStorageDriver driver)
    {
        options.Validate();
        _options = options; _driver = driver;
    }

    public long MaximumBuildBytes => _options.MaximumBuildBytes;
    public EngineArtifactStorageOptions Options => _options;
    public IStorageDriver Driver => _driver;
    public void ValidateReceiptReference(ArtifactReference reference, ContentIdentity content, string backend, string prefix, long maximumBytes)
    {
        EngineArtifactFormat.Require(backend == _options.Backend && StorageKeys.Valid(prefix)
            && reference.Kind == ArtifactKind.BuildManifest && maximumBytes > 0 && reference.SizeBytes <= (ulong)maximumBytes);
        CheckReference(reference, content, prefix);
    }

    public async Task<ValidatedEngineArtifacts> ValidateAsync(ArtifactReference manifestReference, ContentIdentity content,
        string outputBackend, string outputPrefix, bool dependenciesEnabled, CancellationToken cancellationToken, long? maximumBytes = null)
    {
        await _validationSlots.WaitAsync(cancellationToken);
        using var budget = new ArtifactProgressBudget(cancellationToken);
        try
        {
            EngineArtifactFormat.Require(outputBackend == _options.Backend && StorageKeys.Valid(outputPrefix)
                && manifestReference.Kind == ArtifactKind.BuildManifest);
            CheckReference(manifestReference, content, outputPrefix);
            var manifest = await ReadManifestAsync(manifestReference, budget);
            EngineArtifactFormat.Require(manifest.Content.Equals(content));
            ValidateManifest(manifest, manifestReference, content, outputPrefix, dependenciesEnabled, maximumBytes ?? _options.MaximumBuildBytes);
            foreach (var reference in manifest.Artifacts)
            {
                var stored = await _driver.HeadAsync(reference.Location.Key, budget.Token) ?? throw Missing(reference);
                EngineArtifactFormat.Require(stored.SizeBytes == (long)reference.SizeBytes
                    && (stored.Sha256 is not { } recorded || CryptographicOperations.FixedTimeEquals(recorded, reference.Sha256.Span)));
                budget.Progress();
            }
            return new() { Manifest = manifest, ManifestReference = manifestReference, Artifacts = manifest.Artifacts.ToArray() };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new IOException("Artifact storage made no progress for 60 seconds."); }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or OverflowException or ArgumentException or EndOfStreamException)
        {
            throw new ArtifactValidationException();
        }
        finally { _validationSlots.Release(); }
    }

    private void ValidateManifest(BuildManifest manifest, ArtifactReference manifestReference, ContentIdentity content,
        string outputPrefix, bool dependenciesEnabled, long maximumBytes)
    {
        var ids = new HashSet<Google.Protobuf.ByteString> { manifestReference.ArtifactId };
        var locations = new HashSet<string>(StringComparer.Ordinal) { manifestReference.Location.Key };
        var partitions = new HashSet<uint>();
        uint count = 0;
        EngineArtifactFormat.Require(maximumBytes > 0 && manifestReference.SizeBytes <= (ulong)maximumBytes);
        ulong bytes = manifestReference.SizeBytes;
        foreach (var reference in manifest.Artifacts)
        {
            CheckReference(reference, content, outputPrefix);
            EngineArtifactFormat.Require(reference.Kind != ArtifactKind.BuildManifest && ids.Add(reference.ArtifactId)
                && locations.Add(reference.Location.Key));
            bytes = checked(bytes + reference.SizeBytes);
            EngineArtifactFormat.Require(bytes <= (ulong)maximumBytes);
            if (reference.Partition is { } partition)
            {
                EngineArtifactFormat.Require((count == 0 || count == partition.Count) && partitions.Add(partition.Ordinal));
                count = partition.Count;
            }
        }
        EngineArtifactFormat.Require(count > 0 && partitions.Count == count);
        CheckDataset(ArtifactKind.Dependencies, manifest.Dependencies, dependenciesEnabled);
        // Every build detects credentials, whether or not it masks them.
        CheckDataset(ArtifactKind.Credentials, manifest.Credentials, true);
        void CheckDataset(ArtifactKind kind, DatasetStatus status, bool enabled) => EngineArtifactFormat.Require(
            (enabled ? status is DatasetStatus.Complete or DatasetStatus.Empty : status == DatasetStatus.Disabled)
            && manifest.Artifacts.Count(x => x.Kind == kind) == (enabled ? 1 : 0));
    }

    private void CheckReference(ArtifactReference reference, ContentIdentity content, string outputPrefix)
    {
        EngineArtifactFormat.Require(reference.Content is not null && reference.Content.Equals(content)
            && EngineGuid.TryFromBytes(reference.ArtifactId, out var id) && id != Guid.Empty
            && reference.Kind is ArtifactKind.Shard or ArtifactKind.Dependencies or ArtifactKind.BuildManifest or ArtifactKind.Credentials
            && EngineCompatibility.ArtifactFormats.Contains((int)reference.FormatVersion)
            && reference.Sha256.Length == 32 && reference.SizeBytes is > 0 and <= EngineArtifactFormat.MaximumArtifactBytes
            // Search nodes load shards within the memory they declare; other kinds declare none.
            && (reference.Kind == ArtifactKind.Shard ? reference.ResidentBytes is > 0 and <= long.MaxValue : reference.ResidentBytes == 0)
            && (reference.Kind == ArtifactKind.Shard ? reference.Partition is { Count: > 0 } p && p.Ordinal < p.Count : reference.Partition is null)
            && reference.Location is not null && reference.Location.Backend == _options.Backend
            && StorageKeys.Valid(reference.Location.Key) && reference.Location.Key.StartsWith(outputPrefix + "/", StringComparison.Ordinal));
    }

    // A valid manifest is a metadata artifact, so its bytes are read whole and hashed before they are parsed.
    private async Task<BuildManifest> ReadManifestAsync(ArtifactReference reference, ArtifactProgressBudget budget)
    {
        EngineArtifactFormat.Require(reference.SizeBytes <= EngineArtifactFormat.MaximumMetadataArtifactBytes);
        var bytes = new byte[(int)reference.SizeBytes];
        Stream file;
        try { file = await _driver.OpenReadAsync(reference.Location.Key, budget.Token); }
        catch (StorageKeyNotFoundException) { throw Missing(reference); }
        await using (file)
        {
            var progress = new ArtifactProgressStream(file, budget);
            var read = 0;
            while (read < bytes.Length && await progress.ReadAsync(bytes.AsMemory(read), budget.Token) is var count and > 0) read += count;
            EngineArtifactFormat.Require(read == bytes.Length && await progress.ReadAsync(new byte[1], budget.Token) == 0);
        }
        EngineArtifactFormat.Require(CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), reference.Sha256.Span));
        return (await EngineArtifactFormat.ValidateAsync(new MemoryStream(bytes, writable: false), reference, budget.Token))!;
    }

    private static MissingEngineArtifactException Missing(ArtifactReference reference) => new(reference.Sha256.ToByteArray());
}
