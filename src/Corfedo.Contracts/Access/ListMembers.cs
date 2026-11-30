using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using MessagePack;

namespace Corfedo.Contracts.Access;

public enum AccessMemberKind { User, ServiceAccount }

/// <summary>
/// A page of members in name order (lowercased name, then ID, unnamed members last). The query matches the name or the email of an
/// identity under one of the workspace's working sign-in connections; the filters narrow by workspace role, state, kind and group.
/// <see cref="Removed"/> lists removed members whose local suspension keeps them out instead: admission does not readmit them until an
/// administrator allows them to rejoin.
/// </summary>
[Operation("access.members.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.MembersRead)]
[MessagePackObject]
public sealed record ListMembersRequest : IOperation<ListMembersResponse>
{
    [Key(0)] public int Limit { get; init; } = 50;
    [Key(1)] public string? Cursor { get; init; }
    [Key(2)] public string? Query { get; init; }
    [Key(3)] public AccessMemberRole? Role { get; init; }
    /// <summary>Only members with this status (<see cref="MemberSummary.Status"/>).</summary>
    [Key(4)] public MemberStatus? Status { get; init; }
    [Key(5)] public AccessMemberKind? Kind { get; init; }
    [Key(6)] public Guid? GroupId { get; init; }
    [Key(7)] public bool Removed { get; init; }
    public void Validate()
    {
        if (Query is { Length: > SearchDirectoryRequest.MaximumQueryLength } || Query?.Any(char.IsControl) == true)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A query has at most {SearchDirectoryRequest.MaximumQueryLength} characters without control characters.");
        if (Cursor is { Length: 0 or > SearchDirectoryRequest.MaximumCursorLength })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a cursor from a previous page.");
        if (Limit is < 1 or > 100 || (Role is { } role && !Enum.IsDefined(role)) || (Status is { } status && !Enum.IsDefined(status))
            || (Kind is { } kind && !Enum.IsDefined(kind)) || GroupId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A member page requires a limit of 1–100 and supported filters.");
    }
}

/// <summary>One member with the workspace permissions it holds and their sources.</summary>
[Operation("access.members.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.MembersRead)]
[MessagePackObject]
public sealed record GetMemberRequest : IOperation<GetMemberResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    public void Validate()
    {
        if (ActorId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A member is required.");
    }
}

[MessagePackObject]
public sealed record GetMemberResponse
{
    [Key(0)] public required MemberSummary Member { get; init; }
    [Key(1)] public required IReadOnlyList<MemberTenantRole> TenantRoles { get; init; }
    [Key(2)] public required long AccessRevision { get; init; }
}

/// <summary>A tenant role a member holds: directly (service accounts) when <see cref="Group"/> is null, otherwise through the group.</summary>
[MessagePackObject]
public sealed record MemberTenantRole
{
    [Key(0)] public required AccessTenantRole Role { get; init; }
    [Key(1)] public MemberGroup? Group { get; init; }
}

[MessagePackObject]
public sealed record MemberSummary
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required string DisplayName { get; init; }
    [Key(2)] public required bool IsServiceAccount { get; init; }
    /// <summary>
    /// Active alone with effective access in the workspace, otherwise each condition that withholds it. For removed members only the local
    /// suspension and the account count: a removed membership has no access whatever the directories say.
    /// </summary>
    [Key(3)] public required IReadOnlyList<MemberStatus> Status { get; init; }
    [Key(4)] public required AccessMemberRole Role { get; init; }
    [Key(5)] public required PersonalApiKeyOverride PersonalApiKeys { get; init; }
    /// <summary>The email of the member's identity under a connection of this workspace, preferring the connection of the last sign-in.</summary>
    [Key(6)] public string? Email { get; init; }
    /// <summary>The name of the connection the member last signed in through; null for service accounts and before the first sign-in.</summary>
    [Key(7)] public string? SignInConnectionName { get; init; }
    [Key(8)] public DateTimeOffset? LastSignInAt { get; init; }
    [Key(9)] public required IReadOnlyList<MemberGroup> Groups { get; init; }
    /// <summary>When the member was removed; set only in the listing of removed members.</summary>
    [Key(10)] public DateTimeOffset? RemovedAt { get; init; }
    /// <summary>The provisioning directory that manages the membership: it alone activates, deactivates and removes the member.</summary>
    [Key(11)] public ManagingDirectory? ManagingDirectory { get; init; }
}

/// <summary>The provisioning directory that manages a member or a group, labelled by its sign-in connection and the identity provider of its preset.</summary>
[MessagePackObject]
public sealed record ManagingDirectory
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required string ConnectionName { get; init; }
    [Key(2)] public required AccessSignInTemplate Preset { get; init; }
    [Key(3)] public required Guid ConnectionId { get; init; }
}

[MessagePackObject]
public sealed record MemberGroup
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required string Name { get; init; }
    /// <summary>Who manages the group's members; administrators change only a manual group's.</summary>
    [Key(2)] public AccessGroupSource Source { get; init; }
}

[MessagePackObject]
public sealed record ListMembersResponse
{
    [Key(0)] public required IReadOnlyList<MemberSummary> Members { get; init; }
    [Key(1)] public required long AccessRevision { get; init; }
    [Key(2)] public string? NextCursor { get; init; }
}

/// <summary>
/// A member's repository access: the sources that apply to every repository, and a page of the repositories with direct or group
/// access in name order (lowercased name, then ID). Only repositories whose access the caller may read are listed; the others are counted.
/// A suspended membership confers nothing, and its sources are still listed.
/// </summary>
[Operation("access.members.repository_access.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.MembersRead)]
[MessagePackObject]
public sealed record ListMemberRepositoryAccessRequest : IOperation<ListMemberRepositoryAccessResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public string? Query { get; init; }
    [Key(2)] public string? Cursor { get; init; }
    [Key(3)] public int Limit { get; init; } = 50;
    public void Validate()
    {
        if (ActorId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A member is required.");
        if (Query is { Length: > SearchDirectoryRequest.MaximumQueryLength } || Query?.Any(char.IsControl) == true)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A query has at most {SearchDirectoryRequest.MaximumQueryLength} characters without control characters.");
        if (Cursor is { Length: 0 or > SearchDirectoryRequest.MaximumCursorLength })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a cursor from a previous page.");
        if (Limit is < 1 or > SearchDirectoryRequest.MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A page holds 1–{SearchDirectoryRequest.MaximumLimit} entries.");
    }
}

[MessagePackObject]
public sealed record ListMemberRepositoryAccessResponse
{
    /// <summary>The member's status, as <see cref="MemberSummary.Status"/>: none of the access applies unless it is Active.</summary>
    [Key(0)] public required IReadOnlyList<MemberStatus> Status { get; init; }
    /// <summary>Administrator, base-role, tenant-role and group tenant-role sources, which apply to every repository.</summary>
    [Key(1)] public required IReadOnlyList<RepositoryAccessSource> Everywhere { get; init; }
    [Key(2)] public required IReadOnlyList<MemberRepositoryAccess> Repositories { get; init; }
    [Key(3)] public required int HiddenRepositoryCount { get; init; }
    [Key(4)] public string? NextCursor { get; init; }
    [Key(5)] public required long AccessRevision { get; init; }
}

/// <summary>A repository with the member's direct and group sources on it.</summary>
[MessagePackObject]
public sealed record MemberRepositoryAccess
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required IReadOnlyList<RepositoryAccessSource> Sources { get; init; }
}
