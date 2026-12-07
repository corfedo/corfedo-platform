using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Access;

[Flags]
public enum DirectoryKinds { None = 0, Users = 1, ServiceAccounts = 2, Groups = 4, All = Users | ServiceAccounts | Groups }

public enum DirectoryEntryKind { User, ServiceAccount, Group }

/// <summary>
/// Finds active members and live groups by name for the administrative pickers of the workspace. Requires
/// <see cref="TenantPermissions.DirectoryRead"/>, which administrative roles hold and plain members do not. Entries carry only an ID, a
/// kind and a name. Names contain the query case-insensitively; entries are ordered by lowercased name (unnamed last), kind and ID. A
/// cursor continues the same query and kinds only.
/// </summary>
[Operation("access.directory.search", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.DirectoryRead)]
[MessagePackObject]
public sealed record SearchDirectoryRequest : IOperation<SearchDirectoryResponse>
{
    public const int MaximumQueryLength = 100;
    public const int MaximumLimit = 100;
    public const int MaximumCursorLength = 512;

    [Key(0)] public string? Query { get; init; }
    [Key(1)] public DirectoryKinds Kinds { get; init; } = DirectoryKinds.All;
    [Key(2)] public string? Cursor { get; init; }
    [Key(3)] public int Limit { get; init; } = 50;
    public void Validate() => DirectorySearchRules.Validate(Query, Kinds, DirectoryKinds.All, Cursor, Limit,
        "Choose users, service accounts, groups or a combination.");
}

/// <summary>
/// Finds the users and groups a repository administrator can give access to one repository: active human members and live groups, as
/// <see cref="SearchDirectoryRequest"/> finds them, with the same order and cursor rules. Service-account access is edited on the
/// service account.
/// </summary>
[Operation("access.repositories.candidates.search", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.AdministrationWrite)]
[MessagePackObject]
public sealed record SearchRepositoryCandidatesRequest : IOperation<SearchRepositoryCandidatesResponse>
{
    public const DirectoryKinds Candidates = DirectoryKinds.Users | DirectoryKinds.Groups;

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public string? Query { get; init; }
    [Key(2)] public DirectoryKinds Kinds { get; init; } = Candidates;
    [Key(3)] public string? Cursor { get; init; }
    [Key(4)] public int Limit { get; init; } = 50;
    public void Validate()
    {
        RepositoryAccessRules.Repository(RepositoryId);
        DirectorySearchRules.Validate(Query, Kinds, Candidates, Cursor, Limit, "Choose users, groups or both.");
    }
}

internal static class DirectorySearchRules
{
    public static void Validate(string? query, DirectoryKinds kinds, DirectoryKinds allowed, string? cursor, int limit, string kindsMessage)
    {
        if (query is { Length: > SearchDirectoryRequest.MaximumQueryLength } || query?.Any(char.IsControl) == true)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A query has at most {SearchDirectoryRequest.MaximumQueryLength} characters without control characters.");
        if (kinds == DirectoryKinds.None || (kinds & ~allowed) != 0)
            throw new OperationFailure(FailureCode.InvalidArgument, kindsMessage);
        if (cursor is { Length: 0 or > SearchDirectoryRequest.MaximumCursorLength })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a cursor from a previous page.");
        if (limit is < 1 or > SearchDirectoryRequest.MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A page holds 1–{SearchDirectoryRequest.MaximumLimit} entries.");
    }
}

[MessagePackObject]
public sealed record SearchDirectoryResponse
{
    [Key(0)] public required IReadOnlyList<DirectoryEntry> Entries { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

[MessagePackObject]
public sealed record SearchRepositoryCandidatesResponse
{
    [Key(0)] public required IReadOnlyList<DirectoryEntry> Entries { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

/// <summary>A member or group; a null name renders as an unnamed account.</summary>
[MessagePackObject]
public sealed record DirectoryEntry
{
    [Key(0)] public required DirectoryEntryKind Kind { get; init; }
    [Key(1)] public required Guid Id { get; init; }
    [Key(2)] public string? Name { get; init; }
}
