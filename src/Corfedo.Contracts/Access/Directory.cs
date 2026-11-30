using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Access;

[Flags]
public enum DirectoryKinds { None = 0, Users = 1, ServiceAccounts = 2, Groups = 4, All = Users | ServiceAccounts | Groups }

public enum DirectoryEntryKind { User, ServiceAccount, Group }

/// <summary>
/// Finds active members and live groups by name for sharing and access pickers. Every active member may search; entries carry only an
/// ID, a kind and a name. Names contain the query case-insensitively; entries are ordered by lowercased name (unnamed last), kind and ID.
/// A cursor continues the same query and kinds only.
/// </summary>
[Operation("access.directory.search", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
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
    public void Validate()
    {
        if (Query is { Length: > MaximumQueryLength } || Query?.Any(char.IsControl) == true)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A query has at most {MaximumQueryLength} characters without control characters.");
        if (Kinds == DirectoryKinds.None || (Kinds & ~DirectoryKinds.All) != 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "Choose users, service accounts, groups or a combination.");
        if (Cursor is { Length: 0 or > MaximumCursorLength })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a cursor from a previous page.");
        if (Limit is < 1 or > MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A page holds 1–{MaximumLimit} entries.");
    }
}

[MessagePackObject]
public sealed record SearchDirectoryResponse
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
