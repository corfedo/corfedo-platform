using System.Buffers.Binary;
using System.Text.Json;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Indexing.Artifacts;

public sealed class ArtifactValidationException : Exception
{
    public ArtifactValidationException() : base("Engine artifact validation failed.") { }
}

/// <summary>Reads the engine-owned version 1 framing, the binary identity record and manifest JSON into published protocol types.</summary>
public static class EngineArtifactFormat
{
    public const long MaximumArtifactBytes = 256 * 1024 * 1024;
    public const int MaximumMetadataBytes = 32 * 1024 * 1024;
    /// <summary>Header, directory, identity record and padding around the largest metadata payload.</summary>
    public const long MaximumMetadataArtifactBytes = MaximumMetadataBytes + 4096;
    private const int IdentityBytes = 112;
    private const int ShardSections = 10;

    /// <summary>
    /// Checks the header, the section directory and the identity record against the reference. Shards are
    /// not read further: the SHA-256 computed by storage covers padding and content, and the engine admits
    /// the shard's internals. Other kinds have zero padding and a JSON payload.
    /// </summary>
    public static async Task<BuildManifest?> ValidateAsync(Stream file, ArtifactReference reference, CancellationToken cancellationToken)
    {
        using var payload = await ReadAsync(file, reference, cancellationToken);
        return reference.Kind == ArtifactKind.BuildManifest ? Manifest(payload!.RootElement) : null;
    }

    /// <summary>Validates the artifact as <see cref="ValidateAsync"/> does and returns the section 2 JSON of a non-shard kind.</summary>
    public static async Task<JsonDocument?> ReadAsync(Stream file, ArtifactReference reference, CancellationToken cancellationToken)
    {
        var shard = reference.Kind == ArtifactKind.Shard;
        var sections = shard ? ShardSections : 2;
        var table = new byte[24 + sections * 24];
        await file.ReadExactlyAsync(table, cancellationToken);
        Require(table.AsSpan(0, 8).SequenceEqual("CORFEDO\0"u8) && U32(table, 8) == reference.FormatVersion && EngineCompatibility.ArtifactFormats.Contains((int)reference.FormatVersion)
            && U32(table, 12) == 0 && U32(table, 16) == sections && U32(table, 20) == 0);
        var offsets = new ulong[sections];
        var lengths = new ulong[sections];
        ulong end = (ulong)table.Length;
        for (var i = 0; i < sections; i++)
        {
            var at = 24 + i * 24;
            var offset = U64(table, at + 8);
            var length = U64(table, at + 16);
            // Shard posting sections (6-9) and Source (10) start on 4,096-byte boundaries; every other section on 8.
            var alignment = shard && i + 1 >= 6 ? 4096UL : 8UL;
            var start = (end + alignment - 1) & ~(alignment - 1);
            Require(U32(table, at) == i + 1 && U32(table, at + 4) == 0 && offset == start
                && start <= reference.SizeBytes && length <= reference.SizeBytes - start);
            offsets[i] = offset; lengths[i] = length; end = start + length;
        }
        Require(end == reference.SizeBytes && lengths[0] == IdentityBytes);
        var identity = new byte[IdentityBytes];
        await file.ReadExactlyAsync(identity, cancellationToken);
        Identity(identity, reference);
        if (shard) return null;
        Require(lengths[1] is > 0 and <= MaximumMetadataBytes);
        var padding = new byte[checked((int)(offsets[1] - offsets[0] - IdentityBytes))];
        await file.ReadExactlyAsync(padding, cancellationToken);
        Require(padding.All(b => b == 0));
        return await ReadJsonAsync(file, (int)lengths[1], cancellationToken);
    }

    /// <summary>
    /// The 112-byte identity record: kind, revision length (20 or 32), artifact, tenant and build UUIDs in
    /// protocol byte order, repository, attempt, partition ordinal and count (0 for non-shards), a reserved
    /// word and the revision bytes zero-padded to 32. Every field must equal the reference.
    /// </summary>
    private static void Identity(byte[] record, ArtifactReference reference)
    {
        var revisionBytes = (int)U32(record, 4);
        Require(revisionBytes is 20 or 32 && U32(record, 76) == 0 && record.AsSpan(80 + revisionBytes).IndexOfAnyExcept((byte)0) < 0);
        var partition = reference.Partition;
        Require(U32(record, 0) == HeaderKind(reference.Kind)
            && record.AsSpan(8, 16).SequenceEqual(reference.ArtifactId.Span)
            && record.AsSpan(24, 16).SequenceEqual(reference.Content.TenantId.Span)
            && record.AsSpan(40, 16).SequenceEqual(reference.Content.Build.BuildId.Span)
            && U64(record, 56) == reference.Content.RepositoryId
            && U32(record, 64) == reference.Content.Build.Attempt
            && U32(record, 68) == (partition?.Ordinal ?? 0) && U32(record, 72) == (partition?.Count ?? 0)
            && Convert.ToHexStringLower(record, 80, revisionBytes) == reference.Content.SourceRevision);
    }

    /// <summary>
    /// The kind code of the identity record. The artifact format numbers kinds itself (1, 2, 4, 5), independently of the protocol enum.
    /// </summary>
    public static uint HeaderKind(ArtifactKind kind) => kind switch
    {
        ArtifactKind.Shard => 1,
        ArtifactKind.Dependencies => 2,
        ArtifactKind.BuildManifest => 4,
        ArtifactKind.Credentials => 5,
        _ => throw new ArtifactValidationException()
    };

    private static async Task<JsonDocument> ReadJsonAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
    }

    public static BuildManifest Manifest(JsonElement value)
    {
        // Manifests of builds made before output revisions were recorded have none and read as revision 0.
        var revised = value.TryGetProperty("output_revision", out var revision);
        Fields(value, ["content", "committed_at", "artifacts", "dependencies", "credentials", "diagnostic_counts", .. revised ? ["output_revision"] : Array.Empty<string>()]);
        var outputRevision = 0u;
        Require(!revised || revision.ValueKind == JsonValueKind.Number && revision.TryGetUInt32(out outputRevision));
        var committed = value.GetProperty("committed_at");
        var committedAt = committed.ValueKind == JsonValueKind.Number && committed.TryGetInt64(out var seconds) ? seconds : long.MinValue;
        Require(committedAt >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && committedAt <= DateTimeOffset.MaxValue.ToUnixTimeSeconds());
        var result = new BuildManifest { Content = Content(value.GetProperty("content")),
            CommittedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(committedAt)),
            Dependencies = Status(value.GetProperty("dependencies")),
            Credentials = Status(value.GetProperty("credentials")), OutputRevision = outputRevision };
        foreach (var item in value.GetProperty("artifacts").EnumerateArray())
        {
            Require(result.Artifacts.Count < 4096);
            Fields(item, "id", "content", "kind", "format", "partition", "sha256", "size_bytes", "location", "resident_bytes");
            var location = item.GetProperty("location"); Fields(location, "backend", "key");
            var hash = item.GetProperty("sha256"); Require(hash.GetArrayLength() == 32);
            result.Artifacts.Add(new ArtifactReference { ArtifactId = Uuid(item.GetProperty("id")),
                Content = Content(item.GetProperty("content")), Kind = Kind(item.GetProperty("kind")),
                FormatVersion = item.GetProperty("format").GetUInt32(), Partition = PartitionValue(item.GetProperty("partition")),
                Sha256 = ByteString.CopyFrom(hash.EnumerateArray().Select(x => x.GetByte()).ToArray()),
                SizeBytes = item.GetProperty("size_bytes").GetUInt64(), ResidentBytes = item.GetProperty("resident_bytes").GetUInt64(),
                Location = new StorageLocation { Backend = location.GetProperty("backend").GetString(), Key = location.GetProperty("key").GetString() } });
        }
        // One count per diagnostic code, in strictly increasing ordinal code order; the engine's code vocabulary bounds the list.
        foreach (var item in value.GetProperty("diagnostic_counts").EnumerateArray())
        {
            Require(result.DiagnosticCounts.Count < 1024);
            Fields(item, "code", "count");
            var count = new DiagnosticCount { Code = item.GetProperty("code").GetString(), Count = item.GetProperty("count").GetUInt64() };
            Require(count.Code is { Length: > 0 } && count.Count > 0
                && (result.DiagnosticCounts.Count == 0 || string.CompareOrdinal(result.DiagnosticCounts[^1].Code, count.Code) < 0));
            result.DiagnosticCounts.Add(count);
        }
        return result;
    }

    private static ContentIdentity Content(JsonElement value)
    {
        Fields(value, "tenant_id", "repository_id", "build", "revision");
        var build = value.GetProperty("build"); Fields(build, "build_id", "attempt");
        return new ContentIdentity { TenantId = Uuid(value.GetProperty("tenant_id")), RepositoryId = value.GetProperty("repository_id").GetUInt64(),
            Build = new BuildAttemptIdentity { BuildId = Uuid(build.GetProperty("build_id")), Attempt = build.GetProperty("attempt").GetUInt32() },
            SourceRevision = value.GetProperty("revision").GetString() };
    }
    private static Partition? PartitionValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        Fields(value, "ordinal", "count");
        return new Partition { Ordinal = value.GetProperty("ordinal").GetUInt32(), Count = value.GetProperty("count").GetUInt32() };
    }
    private static ByteString Uuid(JsonElement value)
    {
        var text = value.GetString();
        Require(Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty && id.ToString("D") == text);
        return EngineGuid.ToBytes(id);
    }
    private static ArtifactKind Kind(JsonElement value) => value.GetString() switch
    {
        "Shard" => ArtifactKind.Shard, "Dependencies" => ArtifactKind.Dependencies, "BuildManifest" => ArtifactKind.BuildManifest,
        "Credentials" => ArtifactKind.Credentials,
        _ => throw new ArtifactValidationException()
    };
    private static DatasetStatus Status(JsonElement value) => value.GetString() switch
    {
        "Disabled" => DatasetStatus.Disabled, "Complete" => DatasetStatus.Complete, "Empty" => DatasetStatus.Empty,
        _ => throw new ArtifactValidationException()
    };
    private static void Fields(JsonElement value, params string[] names)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject()) Require(names.Contains(property.Name) && found.Add(property.Name));
        Require(found.Count == names.Length);
    }
    private static uint U32(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at, 4));
    private static ulong U64(byte[] bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at, 8));
    public static void Require(bool valid) { if (!valid) throw new ArtifactValidationException(); }
}
