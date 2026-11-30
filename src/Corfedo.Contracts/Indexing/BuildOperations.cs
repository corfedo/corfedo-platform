using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Indexing;

[Operation("indexing.builds.request", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.IndexingWrite, Check = EntitlementCheck.Steps)]
[MessagePackObject]
public sealed record RequestIndexBuildRequest : IOperation<RequestIndexBuildResponse>
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required long ExpectedConfigurationRevision { get; init; }
    [Key(2)] public required Guid IdempotencyKey { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0 || ExpectedConfigurationRevision <= 0 || IdempotencyKey == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A build request requires a repository, configuration revision and idempotency key.");
    }
}

[MessagePackObject]
public sealed record RequestIndexBuildResponse
{
    [Key(0)] public required IndexBuildSnapshot Build { get; init; }
}
[Operation("indexing.builds.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.IndexingRead)]
[MessagePackObject]
public sealed record GetIndexBuildRequest : IOperation<GetIndexBuildResponse>
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required Guid BuildId { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0 || BuildId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A repository and build identity are required.");
    }
}

[MessagePackObject]
public sealed record GetIndexBuildResponse
{
    [Key(0)] public required IndexBuildSnapshot Build { get; init; }
}
// Unneeded: dropped because the serving build already has its commit and inputs.
public enum BuildStatus { Pending, Running, Accepted, Failed, Superseded, Unneeded }
[MessagePackObject]
public sealed record IndexBuildSnapshot
{
    [Key(0)] public required Guid BuildId { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    [Key(1)] public required long RepositoryId { get; init; }
    [Key(2)] public required long Generation { get; init; }
    [Key(3)] public required long ConfigurationRevision { get; init; }
    [Key(4)] public required string SettingsHash { get; init; }
    [Key(5)] public required string PinnedCommit { get; init; }
    [Key(6)] public required BuildStatus Status { get; init; }
    [Key(7)] public required int CurrentAttemptNumber { get; init; }
}

/// <summary>The repository's builds, newest request first, with each build's origin, outcome and published state.</summary>
[Operation("indexing.builds.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.IndexingRead)]
[MessagePackObject]
public sealed record ListIndexBuildsRequest : IOperation<ListIndexBuildsResponse>
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public string? Cursor { get; init; }
    [Key(2)] public int Limit { get; init; } = 20;
    public void Validate()
    {
        if (RepositoryId <= 0 || Limit is < 1 or > 100 || Cursor is { Length: 0 or > 32 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a positive repository ID, a page limit of 1–100 and a cursor from a previous page.");
    }
}

[MessagePackObject]
public sealed record ListIndexBuildsResponse
{
    [Key(0)] public required IReadOnlyList<IndexBuildEntry> Builds { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

// InputsChanged: a rebuild at the same commit after the build inputs changed.
public enum BuildOrigin { Manual, AutomaticFirstBuild, ChangeCheck, InputsChanged }
// Why the last attempt of a failed build ended: the indexer's failure kind, a lease that expired, output that failed validation, or
// the forge refusing access to the repository before the attempt was assigned.
public enum BuildFailureReason { Fetch, Extraction, Storage, Cancelled, ResourceLimit, Internal, TimedOut, InvalidOutput, SourceAccess }

[MessagePackObject]
public sealed record IndexBuildEntry
{
    [Key(0)] public required Guid BuildId { get; init; }
    [Key(1)] public required BuildOrigin Origin { get; init; }
    // The member of a manual build, the rule of an automatic first build, the connection of a change check.
    [Key(2)] public Guid? RequestedBy { get; init; }
    [Key(3)] public string? RequestedByName { get; init; }
    [Key(4)] public Guid? RuleId { get; init; }
    [Key(5)] public string? RuleName { get; init; }
    [Key(6)] public Guid? ForgeConnectionId { get; init; }
    [Key(7)] public string? ConnectionName { get; init; }
    [Key(8)] public required string RefSelector { get; init; }
    [Key(9)] public required string PinnedCommit { get; init; }
    [Key(10)] public required BuildStatus Status { get; init; }
    // True while the build is the repository's published build.
    [Key(11)] public required bool Published { get; init; }
    [Key(12)] public required DateTimeOffset RequestedAt { get; init; }
    // When the first attempt was assigned to an indexer, and when the last attempt of an accepted or failed build ended.
    [Key(13)] public DateTimeOffset? StartedAt { get; init; }
    [Key(14)] public DateTimeOffset? FinishedAt { get; init; }
    // The accepted attempt's artifacts and manifest.
    [Key(15)] public long? ArtifactBytes { get; init; }
    [Key(16)] public required int Attempts { get; init; }
    [Key(17)] public BuildFailureReason? Failure { get; init; }
    // The indexer's diagnostics of a failed build, for callers with the repository's administration read.
    [Key(18)] public IReadOnlyList<BuildDiagnostic> Diagnostics { get; init; } = [];
}

[MessagePackObject]
public sealed record BuildDiagnostic
{
    [Key(0)] public required string Code { get; init; }
    [Key(1)] public required string Message { get; init; }
    [Key(2)] public string? Path { get; init; }
}
