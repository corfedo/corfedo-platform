using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Sources;
using MessagePack;

namespace Corfedo.Contracts.Repositories;

/// <summary>
/// Turns indexing of a repository on or off. Off stops pending and running builds and change checks; the published build keeps
/// serving. On builds nothing by itself: a build still pending resumes, and Index now or the next change check builds a new commit.
/// </summary>
[Operation("catalog.repositories.set_indexing", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.IndexingWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetRepositoryIndexingRequest : IOperation<SetRepositoryIndexingResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required bool Enabled { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0 || ExpectedRevision <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive repository ID and expected revision are required.");
    }
}

[MessagePackObject]
public sealed record SetRepositoryIndexingResponse
{
    [Key(0)] public required bool IndexingEnabled { get; init; }
    [Key(1)] public required long Revision { get; init; }
}

/// <summary>The forge connections linked to the repository, in the order builds choose among them.</summary>
[Operation("catalog.repository_connections.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.IndexingRead)]
[MessagePackObject]
public sealed record ListRepositoryConnectionsRequest : IOperation<ListRepositoryConnectionsResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive repository ID is required.");
    }
}

[MessagePackObject]
public sealed record ListRepositoryConnectionsResponse
{
    [Key(0)] public required IReadOnlyList<RepositoryConnectionEntry> Connections { get; init; }
}

[MessagePackObject]
public sealed record RepositoryConnectionEntry
{
    [Key(0)] public required Guid ForgeConnectionId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required SourceProvider Provider { get; init; }
    // False while the connection is disabled.
    [Key(3)] public required bool Enabled { get; init; }
    // The connection builds use: the first enabled one on the repository's forge, preferring connections that can find the repository.
    [Key(4)] public required bool UsedForBuilds { get; init; }
    // When the forge last answered through this connection that no repository has the repository's forge ID; null while it is found.
    [Key(5)] public DateTimeOffset? MissingSince { get; init; }
}
