using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Repositories;

/// <summary>
/// Repositories the caller can identify, for administrators choosing repositories and agents finding them by name: those whose canonical
/// name contains the query, case-insensitively, ordered by canonical name and ID. With another <see cref="Permission"/>, only repositories
/// the caller holds it on are listed and counted. A cursor continues the same query and permission only.
/// </summary>
[Operation("catalog.repository_choices.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.MetadataRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record ListRepositoryChoicesRequest : IOperation<ListRepositoryChoicesResponse>
{
    public const int MaximumQueryLength = 256;
    public const int MaximumLimit = 100;
    public const int MaximumCursorLength = 512;

    [Key(0)] public string? Query { get; init; }
    [Key(1)] public string? Cursor { get; init; }
    [Key(2)] public int Limit { get; init; } = 50;
    // MetadataRead, CodeRead, DependenciesRead or SecurityRead.
    [Key(3)] public RepositoryPermissions Permission { get; init; } = RepositoryPermissions.MetadataRead;
    public void Validate()
    {
        if (!RepositoryPermissionFilter.Listable(Permission))
            throw new OperationFailure(FailureCode.InvalidArgument, "List repositories by metadata, code, dependencies or security read permission.");
        if (Query is { Length: > MaximumQueryLength } || Query?.Any(char.IsControl) == true)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A query has at most {MaximumQueryLength} characters without control characters.");
        if (Cursor is { Length: 0 or > MaximumCursorLength })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a cursor from a previous page.");
        if (Limit is < 1 or > MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A page holds 1–{MaximumLimit} repositories.");
    }
}

[MessagePackObject]
public sealed record ListRepositoryChoicesResponse
{
    [Key(0)] public required IReadOnlyList<RepositoryChoice> Repositories { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    /// <summary>The repositories matching the query.</summary>
    [Key(2)] public required long Total { get; init; }
    /// <summary>The matching repositories ordered before this page.</summary>
    [Key(3)] public required long Start { get; init; }
}

/// <summary>
/// A repository the caller can identify, by canonical name, and whether the caller can read its code. A repository with a serving build has
/// the ref that build indexed (<c>HEAD</c>, a <c>refs/heads/</c> or <c>refs/tags/</c> name, or a commit SHA), its full commit SHA and the
/// commit's committer date; these are repository details, so they do not require code read.
/// </summary>
[MessagePackObject]
public sealed record RepositoryChoice
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required string Provider { get; init; }
    [Key(3)] public required string ForgeHost { get; init; }
    [Key(4)] public required bool CodeReadable { get; init; }
    [Key(5)] public string? IndexedRef { get; init; }
    [Key(6)] public string? Commit { get; init; }
    [Key(7)] public DateTimeOffset? CommittedAt { get; init; }
}
