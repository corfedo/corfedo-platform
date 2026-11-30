using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;

namespace Corfedo.Features.Engine;

/// <summary>
/// Maps protocol artifact kinds to the stored <see cref="IndexArtifactKind"/> and back. The two enums number their members
/// independently: stored values stay fixed for existing rows while the protocol renumbers.
/// </summary>
public static class EngineArtifactKinds
{
    public static IndexArtifactKind Stored(ArtifactKind kind) => kind switch
    {
        ArtifactKind.Shard => IndexArtifactKind.Shard,
        ArtifactKind.Dependencies => IndexArtifactKind.Dependencies,
        ArtifactKind.BuildManifest => IndexArtifactKind.BuildManifest,
        ArtifactKind.Credentials => IndexArtifactKind.Credentials,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown engine artifact kind.")
    };

    public static ArtifactKind Protocol(IndexArtifactKind kind) => kind switch
    {
        IndexArtifactKind.Shard => ArtifactKind.Shard,
        IndexArtifactKind.Dependencies => ArtifactKind.Dependencies,
        IndexArtifactKind.BuildManifest => ArtifactKind.BuildManifest,
        IndexArtifactKind.Credentials => ArtifactKind.Credentials,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown stored artifact kind.")
    };
}
