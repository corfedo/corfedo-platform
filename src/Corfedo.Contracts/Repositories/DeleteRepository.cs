using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Sources;
using MessagePack;

namespace Corfedo.Contracts.Repositories;

[Operation("catalog.repositories.delete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.AdministrationWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record DeleteRepositoryRequest : IOperation<DeleteRepositoryResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0 || ExpectedRevision <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive repository ID and expected revision are required.");
    }
}

[MessagePackObject]
public sealed record DeleteRepositoryResponse
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public long RepositoryId { get; init; }
    [Key(1)] public long FenceRevision { get; init; }
    [Key(2)] public long AccessRevision { get; init; }
}

/// <summary>
/// A repository's catalogue entry with the revision that administration changes expect, its forge web page when one is known, and
/// its status and published build as the repository directory derives them.
/// </summary>
[Operation("catalog.repositories.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.MetadataRead)]
[MessagePackObject]
public sealed record GetRepositoryRequest : IOperation<GetRepositoryResponse>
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
public sealed record GetRepositoryResponse
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required SourceProvider Provider { get; init; }
    [Key(2)] public required string ForgeOrigin { get; init; }
    [Key(3)] public required string Name { get; init; }
    [Key(4)] public required bool IndexingEnabled { get; init; }
    [Key(5)] public required bool Archived { get; init; }
    [Key(6)] public required bool Fork { get; init; }
    [Key(7)] public required bool Public { get; init; }
    [Key(8)] public required long Revision { get; init; }
    [Key(9)] public string? WebUrl { get; init; }
    [Key(10)] public required RepositoryStatus Status { get; init; }
    // The current build while it is not the published one.
    [Key(11)] public RepositoryBuild? Build { get; init; }
    [Key(12)] public Guid? PublishedBuildId { get; init; }
    [Key(13)] public string? PublishedCommit { get; init; }
    // The ref selector the published build was requested for.
    [Key(14)] public string? PublishedRef { get; init; }
    [Key(15)] public DateTimeOffset? PublishedAt { get; init; }
    [Key(16)] public RepositoryFileWebUrl? FileWebUrl { get; init; }
    // The caller's permissions on the repository.
    [Key(17)] public required RepositoryPermissions Permissions { get; init; }
    // The latest change check: when it ran, the commit it saw and its failure. A check without a commit or a failure found the repository
    // without commits. Present only for callers with the repository's IndexingRead.
    [Key(18)] public DateTimeOffset? LastCheckedAt { get; init; }
    [Key(19)] public string? LastSeenCommit { get; init; }
    [Key(20)] public SourceErrorCategory? LastCheckFailure { get; init; }
    [Key(21)] public DateTimeOffset? LastCheckFailedAt { get; init; }
    // The current build failed at the latest commit seen; synchronization waits for a new commit or a manual request.
    [Key(22)] public bool FailedAtLatestCommit { get; init; }
    // Since when no connection finds the repository on its forge; names and default scopes leave it out, its ID still addresses it.
    [Key(23)] public DateTimeOffset? GoneSince { get; init; }
    // Committer date of PublishedCommit.
    [Key(24)] public DateTimeOffset? PublishedCommitDate { get; init; }
}

// Forge web URL patterns for the repository's files: {commit} is a full commit SHA, {path} the file path with each segment
// percent-escaped, and {start} and {end} (Lines only) a 1-based inclusive line range.
[MessagePackObject]
public sealed record RepositoryFileWebUrl
{
    [Key(0)] public required string File { get; init; }
    [Key(1)] public required string Lines { get; init; }
}

[Message("catalog.repository_deletion_requested")]
public sealed record RepositoryDeletionRequested : IEvent
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required long FenceRevision { get; init; }
}
