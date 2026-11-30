using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Runtime.Persistence.Storage;

namespace Corfedo.Testing.Application.Engine;

/// <summary>
/// Engine artifact settings over a disk namespace and the storage identity its marker holds, carried to the processes that test probes
/// start. A host takes the identity from its database instead (<see cref="SharedStorageIdentity"/>).
/// </summary>
public sealed record EngineArtifactSettings
{
    public required StorageOptions Storage { get; init; }
    public required Guid Identity { get; init; }
    public required EngineArtifactStorageOptions Artifacts { get; init; }

    public EngineArtifactStorage Create() => new(Artifacts, new DiskStorageDriver(Storage, Identity));

    /// <summary>The <c>Storage</c> and <c>Indexing:Artifacts</c> configuration values.</summary>
    public Dictionary<string, string?> Values() => new()
    {
        ["Storage:Driver"] = Storage.Driver.ToString(), ["Storage:Disk:Root"] = Storage.Disk.Root, ["Indexing:Artifacts:Backend"] = Artifacts.Backend,
        ["Indexing:Artifacts:MaximumBuildBytes"] = Artifacts.MaximumBuildBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
}

/// <summary>Container-format fixtures; full worker compatibility is qualified separately with the published executable.</summary>
public sealed class EngineArtifactFixture : IDisposable
{
    private readonly string _root;
    private readonly bool _ownsRoot;
    /// <summary>The disk namespace's root directory.</summary>
    public string Root => _root;
    public EngineArtifactSettings Settings { get; }
    public EngineArtifactStorageOptions Options => Settings.Artifacts;
    /// <summary>The storage identity the namespace's marker holds.</summary>
    public Guid StorageIdentity => Settings.Identity;
    public DiskStorageDriver Driver { get; }
    public EngineArtifactStorage Storage { get; }
    public string Prefix { get; set; } = "attempts/test/1";
    public ContentIdentity Content { get; set; } = new() { TenantId = EngineGuid.ToBytes(Guid.NewGuid()), RepositoryId = 37,
        Build = new() { BuildId = EngineGuid.ToBytes(Guid.NewGuid()), Attempt = 1 }, SourceRevision = new string('a', 40) };
    // Committer date that Manifest writes.
    public DateTimeOffset CommittedAt { get; set; } = new(2026, 10, 20, 12, 32, 5, TimeSpan.Zero);
    public EngineArtifactFixture(string? root = null, EngineArtifactStorageOptions? artifacts = null)
    {
        _root = root ?? Path.Combine(Path.GetTempPath(), "corfedo-artifacts-" + Guid.NewGuid().ToString("N"));
        _ownsRoot = root is null;
        Directory.CreateDirectory(_root);
        var marker = Path.Combine(_root, StorageKeys.RootIdentityMarker);
        if (!File.Exists(marker)) File.WriteAllText(marker, Guid.NewGuid().ToString("D"));
        Settings = new()
        {
            Storage = new() { Disk = new() { Root = _root } }, Identity = Guid.Parse(File.ReadAllText(marker)),
            Artifacts = (artifacts ?? new EngineArtifactStorageOptions()) with { MaximumBuildBytes = 256 * 1024 * 1024 }
        };
        Driver = new(Settings.Storage, Settings.Identity);
        Storage = new(Settings.Artifacts, Driver);
    }
    public string Source(ArtifactReference reference) => Path.Combine(_root, reference.Location.Key);
    public Task<ValidatedEngineArtifacts> ValidateAsync(ArtifactReference reference, bool datasets = false, CancellationToken cancellationToken = default) =>
        Storage.ValidateAsync(reference, Content, "shared", Prefix, datasets, cancellationToken);

    /// <summary>The resident bytes the fixture's shards declare.</summary>
    public const ulong ShardResidentBytes = 4096;
    public ArtifactReference[] Shards(int count = 2) => Enumerable.Range(0, count)
        .Select(i => Write(ArtifactKind.Shard, new Partition { Ordinal = (uint)i, Count = (uint)count })).ToArray();
    /// <summary>A build manifest of <paramref name="artifacts"/>, with an empty credentials artifact added when they hold none.</summary>
    public ArtifactReference Manifest(IEnumerable<ArtifactReference> artifacts, bool datasets = false, Action<JsonObject>? mutate = null)
    {
        var members = artifacts.ToList();
        if (!members.Any(x => x.Kind == ArtifactKind.Credentials)) members.Add(Credentials());
        var body = new JsonObject { ["content"] = Identity(Content), ["committed_at"] = CommittedAt.ToUnixTimeSeconds(), ["artifacts"] = new JsonArray(members.Select(Reference).ToArray()),
            ["dependencies"] = datasets ? "Empty" : "Disabled", ["credentials"] = "Empty", ["diagnostic_counts"] = new JsonArray(),
            ["output_revision"] = EngineCompatibility.OutputRevision };
        mutate?.Invoke(body);
        return Write(ArtifactKind.BuildManifest, payload: body);
    }
    public ArtifactReference Credentials() => Write(ArtifactKind.Credentials, payload: new JsonObject { ["files"] = new JsonArray(), ["omitted"] = 0 });
    public ArtifactReference Write(ArtifactKind kind, Partition? partition = null, JsonNode? payload = null)
    {
        var reference = new ArtifactReference { ArtifactId = EngineGuid.ToBytes(Guid.NewGuid()), Content = Content.Clone(), Kind = kind, FormatVersion = 1, Partition = partition,
            ResidentBytes = kind == ArtifactKind.Shard ? ShardResidentBytes : 0,
            Location = new() { Backend = "shared", Key = Prefix + "/" + Guid.NewGuid().ToString("N") } };
        byte[][] sections = kind == ArtifactKind.Shard
            ? [Identity(reference), .. Enumerable.Repeat(Array.Empty<byte>(), 8), "source"u8.ToArray()]
            : [Identity(reference), JsonSerializer.SerializeToUtf8Bytes(payload ?? new JsonArray())];
        Replace(reference, Frame(sections, pageAligned: kind == ArtifactKind.Shard)); return reference;
    }
    /// <summary>The 112-byte identity record of <paramref name="reference"/>.</summary>
    public static byte[] Identity(ArtifactReference reference)
    {
        var revision = Convert.FromHexString(reference.Content.SourceRevision);
        var record = new byte[112];
        BinaryPrimitives.WriteUInt32LittleEndian(record, FormatKind(reference.Kind));
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), (uint)revision.Length);
        reference.ArtifactId.Span.CopyTo(record.AsSpan(8)); reference.Content.TenantId.Span.CopyTo(record.AsSpan(24));
        reference.Content.Build.BuildId.Span.CopyTo(record.AsSpan(40));
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(56), reference.Content.RepositoryId);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(64), reference.Content.Build.Attempt);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(68), reference.Partition?.Ordinal ?? 0);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(72), reference.Partition?.Count ?? 0);
        revision.CopyTo(record.AsSpan(80));
        return record;
    }
    /// <summary>The engine artifact format's own kind codes, as the engine writes them; they differ from the protocol enum values.</summary>
    public static uint FormatKind(ArtifactKind kind) => kind switch
    {
        ArtifactKind.Shard => 1, ArtifactKind.Dependencies => 2, ArtifactKind.BuildManifest => 4, ArtifactKind.Credentials => 5,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };
    /// <summary>
    /// Header, section directory and zero-padded sections. With <paramref name="pageAligned"/>, sections 6 and
    /// later start on 4,096-byte boundaries (the shard layout); every other section starts on 8.
    /// </summary>
    public static byte[] Frame(byte[][] sections, bool pageAligned, uint headerWord = 0)
    {
        using var bytes = new MemoryStream(); using var writer = new BinaryWriter(bytes);
        writer.Write("CORFEDO\0"u8); writer.Write(1U); writer.Write(headerWord); writer.Write((uint)sections.Length); writer.Write(0U);
        var offsets = new ulong[sections.Length];
        var end = (ulong)(24 + sections.Length * 24);
        for (var i = 0; i < sections.Length; i++)
        {
            var alignment = pageAligned && i + 1 >= 6 ? 4096UL : 8UL;
            offsets[i] = (end + alignment - 1) & ~(alignment - 1);
            writer.Write((uint)i + 1); writer.Write(0U); writer.Write(offsets[i]); writer.Write((ulong)sections[i].Length);
            end = offsets[i] + (ulong)sections[i].Length;
        }
        for (var i = 0; i < sections.Length; i++) { writer.Write(new byte[offsets[i] - (ulong)bytes.Length]); writer.Write(sections[i]); }
        writer.Flush(); return bytes.ToArray();
    }
    /// <summary>A JSON identity header in place of the identity record; the version 1 layout rejects it.</summary>
    public static byte[] JsonIdentity(ArtifactReference reference) => JsonSerializer.SerializeToUtf8Bytes(new JsonObject {
        ["content"] = Identity(reference.Content), ["artifact_id"] = EngineGuid.FromBytes(reference.ArtifactId).ToString("D"),
        ["kind"] = reference.Kind.ToString(), ["partition"] = Part(reference.Partition) });
    public void Replace(ArtifactReference reference, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source(reference))!); File.WriteAllBytes(Source(reference), bytes);
        reference.SizeBytes = (ulong)bytes.Length; reference.Sha256 = ByteString.CopyFrom(SHA256.HashData(bytes));
    }
    private static JsonObject Reference(ArtifactReference reference) => new() {
        ["id"] = EngineGuid.FromBytes(reference.ArtifactId).ToString("D"), ["content"] = Identity(reference.Content), ["kind"] = reference.Kind.ToString(), ["format"] = reference.FormatVersion,
        ["partition"] = Part(reference.Partition), ["sha256"] = new JsonArray(reference.Sha256.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray()),
        ["size_bytes"] = reference.SizeBytes, ["resident_bytes"] = reference.ResidentBytes, ["location"] = new JsonObject { ["backend"] = reference.Location.Backend, ["key"] = reference.Location.Key } };
    private static JsonObject Identity(ContentIdentity content) => new() { ["tenant_id"] = EngineGuid.FromBytes(content.TenantId).ToString("D"), ["repository_id"] = content.RepositoryId,
        ["build"] = new JsonObject { ["build_id"] = EngineGuid.FromBytes(content.Build.BuildId).ToString("D"), ["attempt"] = content.Build.Attempt }, ["revision"] = content.SourceRevision };
    private static JsonObject? Part(Partition? partition) => partition is null ? null : new JsonObject { ["ordinal"] = partition.Ordinal, ["count"] = partition.Count };
    /// <summary>Copies every object of the disk namespace to <paramref name="target"/> under the same keys, as an indexer on that storage would write them.</summary>
    public async Task CopyToAsync(IStorageDriver target, CancellationToken cancellationToken)
    {
        await foreach (var item in Driver.ListAsync("", cancellationToken))
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(_root, item.Key), cancellationToken);
            await target.PutAsync(item.Key, new MemoryStream(bytes), SHA256.HashData(bytes), cancellationToken);
        }
    }
    // Tests that make storage unavailable delete the root themselves.
    public void Dispose() { if (_ownsRoot && Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
