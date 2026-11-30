using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Sources;
using MessagePack;

namespace Corfedo.Contracts.Repositories;

/// <summary>
/// Whether search can use a repository now, whether indexing is on or off. Only <see cref="Searchable"/> is searchable; the other values
/// say why not: <see cref="Unavailable"/> has a published build that no search node serves, <see cref="Indexing"/> and <see cref="Failed"/>
/// have nothing published while the first build prepares or after it failed, and <see cref="NotIndexed"/> has no build, or nothing published
/// while indexing is turned off.
/// </summary>
public enum RepositoryStatus { Searchable, Unavailable, Indexing, Failed, NotIndexed }

/// <summary>The state of a current build that is not the published one: preparing, or failed.</summary>
public enum RepositoryBuildState { InProgress, Failed }

/// <summary>Where a preparing build is: queued, a worker phase from the current attempt, or accepted and waiting for serving nodes.</summary>
public enum RepositoryIndexingPhase { Queued, Fetching, Extracting, Indexing, Uploading, Reporting, Publishing }

/// <summary>
/// The repository's current build while it is not the published one: preparing, with its phase, or failed. Absent when the published build
/// is current, when there is no build, and while indexing is turned off.
/// </summary>
[MessagePackObject]
public sealed record RepositoryBuild
{
    [Key(0)] public required RepositoryBuildState State { get; init; }
    [Key(1)] public RepositoryIndexingPhase? Phase { get; init; }
}

/// <summary>The order of the repository directory.</summary>
public enum RepositoryDirectorySort
{
    /// <summary>Forge origin, then current name case-insensitively, then ID.</summary>
    Name,
    /// <summary>Most recently published build first; repositories without one follow, newest ID first.</summary>
    LastPublished,
    /// <summary>Newest committer date of the published build's commit first; repositories without a published build follow, newest ID first.</summary>
    LastCommit
}

/// <summary>
/// The repository directory: repositories the caller can identify whose canonical name contains the query, case-insensitively,
/// optionally linked to one forge connection, in one status or with a current build in one state, archived or not, forks or not, public or private,
/// with indexing on or off, in the requested order. Repositories gone from their forge are listed only
/// with <see cref="Gone"/>, and then only they are. With another <see cref="Permission"/>, only repositories the caller holds it on are listed
/// and counted. A cursor continues the same filters and order only.
/// </summary>
[Operation("catalog.repository_directory.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.MetadataRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record ListRepositoryDirectoryRequest : IOperation<ListRepositoryDirectoryResponse>
{
    public const int MaximumQueryLength = 256;
    public const int MaximumLimit = 100;
    public const int MaximumCursorLength = 512;

    [Key(0)] public string? Query { get; init; }
    [Key(1)] public Guid? Source { get; init; }
    [Key(2)] public RepositoryStatus? Status { get; init; }
    [Key(3)] public string? Cursor { get; init; }
    [Key(4)] public int Limit { get; init; } = 50;
    [Key(5)] public RepositoryDirectorySort Sort { get; init; }
    [Key(6)] public bool Gone { get; init; }
    [Key(7)] public RepositoryBuildState? Build { get; init; }
    // MetadataRead, CodeRead, DependenciesRead or SecurityRead.
    [Key(8)] public RepositoryPermissions Permission { get; init; } = RepositoryPermissions.MetadataRead;
    // The forge's flags from discovery; null keeps both values.
    [Key(9)] public bool? Archived { get; init; }
    [Key(10)] public bool? Fork { get; init; }
    [Key(11)] public bool? Public { get; init; }
    // Whether indexing is turned on; null keeps both values.
    [Key(12)] public bool? IndexingEnabled { get; init; }
    public void Validate()
    {
        if (!RepositoryPermissionFilter.Listable(Permission))
            throw new OperationFailure(FailureCode.InvalidArgument, "List repositories by metadata, code, dependencies or security read permission.");
        if (Query is { Length: > MaximumQueryLength } || Query?.Any(char.IsControl) == true)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A query has at most {MaximumQueryLength} characters without control characters.");
        if (Source == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A source is a forge connection ID.");
        if (Status is { } status && !Enum.IsDefined(status))
            throw new OperationFailure(FailureCode.InvalidArgument, "Unknown repository status.");
        if (Build is { } build && !Enum.IsDefined(build))
            throw new OperationFailure(FailureCode.InvalidArgument, "Unknown build state.");
        if (!Enum.IsDefined(Sort))
            throw new OperationFailure(FailureCode.InvalidArgument, "Unknown repository order.");
        if (Cursor is { Length: 0 or > MaximumCursorLength })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a cursor from a previous page.");
        if (Limit is < 1 or > MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A page holds 1–{MaximumLimit} repositories.");
    }
}

/// <summary>
/// How many repositories the caller can identify there are, in total, per status and per state of a current build that is not the published
/// one, how many have indexing turned off, and how many of them are gone from their forge; gone repositories count only in
/// <see cref="SummarizeRepositoryDirectoryResponse.Gone"/>.
/// Statuses and build states without repositories are left out.
/// </summary>
[Operation("catalog.repository_directory.summarize", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.MetadataRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record SummarizeRepositoryDirectoryRequest : IOperation<SummarizeRepositoryDirectoryResponse>;

[MessagePackObject]
public sealed record SummarizeRepositoryDirectoryResponse
{
    [Key(0)] public required long Total { get; init; }
    [Key(1)] public required IReadOnlyList<RepositoryStatusCount> Statuses { get; init; }
    [Key(2)] public long Gone { get; init; }
    [Key(3)] public required IReadOnlyList<RepositoryBuildCount> Builds { get; init; }
    [Key(4)] public long IndexingOff { get; init; }
}

[MessagePackObject]
public sealed record RepositoryStatusCount
{
    [Key(0)] public required RepositoryStatus Status { get; init; }
    [Key(1)] public required long Repositories { get; init; }
}

[MessagePackObject]
public sealed record RepositoryBuildCount
{
    [Key(0)] public required RepositoryBuildState State { get; init; }
    [Key(1)] public required long Repositories { get; init; }
}

[MessagePackObject]
public sealed record ListRepositoryDirectoryResponse
{
    [Key(0)] public required IReadOnlyList<RepositoryDirectoryEntry> Repositories { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    // Every repository the filters match, on all pages.
    [Key(2)] public required long Total { get; init; }
}

/// <summary>
/// A directory row: the repository by canonical name, its forge flags, whether the caller can read its code, its status, whether indexing is on,
/// its current build while that is not the published one, and its published build (absent when nothing is published).
/// </summary>
[MessagePackObject]
public sealed record RepositoryDirectoryEntry
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required string Provider { get; init; }
    [Key(3)] public required string ForgeHost { get; init; }
    [Key(4)] public required bool CodeReadable { get; init; }
    [Key(5)] public required RepositoryStatus Status { get; init; }
    [Key(6)] public RepositoryBuild? Build { get; init; }
    [Key(7)] public Guid? PublishedBuildId { get; init; }
    [Key(8)] public string? PublishedCommit { get; init; }
    [Key(9)] public DateTimeOffset? PublishedAt { get; init; }
    /// <summary>
    /// The latest change check: when it ran, the commit it saw and its failure. A check without a commit or a failure found the repository
    /// without commits. Present only with the repository's IndexingRead.
    /// </summary>
    [Key(10)] public DateTimeOffset? LastCheckedAt { get; init; }
    [Key(11)] public string? LastSeenCommit { get; init; }
    [Key(12)] public SourceErrorCategory? LastCheckFailure { get; init; }
    [Key(13)] public DateTimeOffset? LastCheckFailedAt { get; init; }
    /// <summary>The current build failed at the latest commit seen; synchronization waits for a new commit or a manual request.</summary>
    [Key(14)] public bool FailedAtLatestCommit { get; init; }
    /// <summary>Since when no connection finds the repository on its forge; set only in the gone listing.</summary>
    [Key(15)] public DateTimeOffset? GoneSince { get; init; }
    /// <summary>Committer date of <see cref="PublishedCommit"/>.</summary>
    [Key(16)] public DateTimeOffset? PublishedCommitDate { get; init; }
    /// <summary>Archived, fork and public as discovery last read them from the forge; forge internal visibility is private.</summary>
    [Key(17)] public required bool Archived { get; init; }
    [Key(18)] public required bool Fork { get; init; }
    [Key(19)] public required bool Public { get; init; }
    [Key(20)] public required bool IndexingEnabled { get; init; }
}
