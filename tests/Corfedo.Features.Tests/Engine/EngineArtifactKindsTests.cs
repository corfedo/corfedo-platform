using System.Buffers.Binary;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Testing.Application.Engine;
using Google.Protobuf;

namespace Corfedo.Features.Tests.Engine;

/// <summary>
/// The protocol, the stored rows and the artifact format number artifact kinds independently: protocol 1-4, stored and on disk 1, 2, 4, 5.
/// </summary>
[Trait("Category", "Unit")]
public sealed class EngineArtifactKindsTests
{
    [Theory]
    [InlineData(ArtifactKind.Shard, IndexArtifactKind.Shard, 1, 1)]
    [InlineData(ArtifactKind.Dependencies, IndexArtifactKind.Dependencies, 2, 2)]
    [InlineData(ArtifactKind.BuildManifest, IndexArtifactKind.BuildManifest, 3, 4)]
    [InlineData(ArtifactKind.Credentials, IndexArtifactKind.Credentials, 4, 5)]
    public void Protocol_and_stored_kinds_map_by_name_not_number(ArtifactKind protocol, IndexArtifactKind stored, int protocolValue, int storedValue)
    {
        Assert.Equal(protocolValue, (int)protocol); Assert.Equal(storedValue, (int)stored);
        Assert.Equal(stored, EngineArtifactKinds.Stored(protocol));
        Assert.Equal(protocol, EngineArtifactKinds.Protocol(stored));
        Assert.Equal((uint)storedValue, EngineArtifactFormat.HeaderKind(protocol));
    }

    [Fact]
    public void Unknown_kinds_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EngineArtifactKinds.Stored(ArtifactKind.Unspecified));
        Assert.Throws<ArgumentOutOfRangeException>(() => EngineArtifactKinds.Protocol((IndexArtifactKind)3));
        Assert.Throws<ArtifactValidationException>(() => EngineArtifactFormat.HeaderKind(ArtifactKind.Unspecified));
    }

    [Theory]
    [InlineData(ArtifactKind.Dependencies, 2u, 3u)]
    [InlineData(ArtifactKind.BuildManifest, 4u, 3u)]
    [InlineData(ArtifactKind.Credentials, 5u, 4u)]
    public async Task Identity_record_kind_is_the_format_code(ArtifactKind kind, uint formatCode, uint otherCode)
    {
        Assert.NotNull(await EngineArtifactFormat.ReadAsync(new MemoryStream(Artifact(kind, formatCode, out var reference)), reference,
            TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArtifactValidationException>(() => EngineArtifactFormat.ReadAsync(
            new MemoryStream(Artifact(kind, otherCode, out reference)), reference, TestContext.Current.CancellationToken));
    }

    private static byte[] Artifact(ArtifactKind kind, uint identityKind, out ArtifactReference reference)
    {
        var draft = new ArtifactReference { ArtifactId = EngineGuid.ToBytes(Guid.NewGuid()), Kind = kind, FormatVersion = 1,
            Content = new() { TenantId = EngineGuid.ToBytes(Guid.NewGuid()), RepositoryId = 1,
                Build = new() { BuildId = EngineGuid.ToBytes(Guid.NewGuid()), Attempt = 1 }, SourceRevision = new string('a', 40) },
            Sha256 = ByteString.CopyFrom(new byte[32]) };
        var identity = EngineArtifactFixture.Identity(draft);
        BinaryPrimitives.WriteUInt32LittleEndian(identity, identityKind);
        var bytes = EngineArtifactFixture.Frame([identity, "[]"u8.ToArray()], pageAligned: false);
        draft.SizeBytes = (ulong)bytes.Length;
        reference = draft;
        return bytes;
    }
}
