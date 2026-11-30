using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Access;

/// <summary>Tenant roles a group can hold. The Administrator membership role is not a role binding.</summary>
public enum AccessTenantRole
{
    AccessManager = 0,
    RepositoryAdministrator = 1,
    RepositoryReader = 2,
    SecurityManager = 3,
    AiAdministrator = 6,
    AuditReader = 7,
    IntegrationAdministrator = 8
}

public enum AccessRepositoryRole { Reader = 0, Admin = 1, Maintainer = 2, Triage = 3, SecurityReader = 4 }

/// <summary>Who manages a group's members: Corfedo administrators, or one sign-in connection's groups claim at each sign-in.</summary>
public enum AccessGroupSource { Manual = 0, SignInClaims = 1, Directory = 2 }

/// <summary>
/// A claims group's source: the sign-in connection whose groups claim places people in the group, and the claim values that do. Values are
/// matched exactly as the provider sends them, for example Entra object IDs or Okta group names.
/// </summary>
[MessagePackObject]
public sealed record GroupClaimsSource
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required IReadOnlyList<string> Values { get; init; }
}

public static class GroupRules
{
    public const int MaximumNameLength = 200;
    public const int MaximumDescriptionLength = 500;
    public const int MaximumMemberChanges = 100;
    public const int MaximumRepositoryChanges = 100;
    public const int MaximumClaimValues = 50;

    /// <summary>Whether <paramref name="name"/> is a valid group name.</summary>
    public static bool IsName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= MaximumNameLength && name == name.Trim() && !name.Any(char.IsControl);

    public static void Name(string name)
    {
        if (!IsName(name))
            throw new OperationFailure(FailureCode.InvalidArgument, $"A group name has 1–{MaximumNameLength} characters without surrounding spaces or control characters.");
    }

    public static void Description(string? description)
    {
        if (description is not null && (description.Length is 0 or > MaximumDescriptionLength || description != description.Trim()))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A group description has 1–{MaximumDescriptionLength} characters without surrounding spaces, or is omitted.");
    }

    public static void Page(string? query, string? cursor, int limit)
    {
        if (query is { Length: > SearchDirectoryRequest.MaximumQueryLength } || query?.Any(char.IsControl) == true)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A query has at most {SearchDirectoryRequest.MaximumQueryLength} characters without control characters.");
        if (cursor is { Length: 0 or > SearchDirectoryRequest.MaximumCursorLength })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a cursor from a previous page.");
        if (limit is < 1 or > SearchDirectoryRequest.MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A page holds 1–{SearchDirectoryRequest.MaximumLimit} entries.");
    }

    public static void Claims(GroupClaimsSource? claims)
    {
        if (claims is null) return;
        if (claims.ConnectionId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A claims group names its sign-in connection.");
        if (claims.Values is null || claims.Values.Count is 0 or > MaximumClaimValues
            || claims.Values.Any(x => string.IsNullOrEmpty(x) || System.Text.Encoding.UTF8.GetByteCount(x) > SignInRules.MaximumGroupValueBytes
                || x.Any(char.IsControl))
            || claims.Values.Distinct(StringComparer.Ordinal).Count() != claims.Values.Count)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A claims group lists 1–{MaximumClaimValues} distinct claim values of 1–{SignInRules.MaximumGroupValueBytes} bytes without control characters.");
    }

    public static void Group(Guid groupId)
    {
        if (groupId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A group is required.");
    }
}

/// <summary>Live groups whose name contains the query, case-insensitively, ordered by lowercased name and ID.</summary>
[Operation("access.groups.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsRead)]
[MessagePackObject]
public sealed record ListGroupsRequest : IOperation<ListGroupsResponse>
{
    [Key(0)] public string? Query { get; init; }
    [Key(1)] public string? Cursor { get; init; }
    [Key(2)] public int Limit { get; init; } = 50;
    public void Validate() => GroupRules.Page(Query, Cursor, Limit);
}

[MessagePackObject]
public sealed record ListGroupsResponse
{
    [Key(0)] public required IReadOnlyList<GroupSummary> Groups { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

[MessagePackObject]
public sealed record GroupSummary
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required int MemberCount { get; init; }
    [Key(3)] public required long Revision { get; init; }
    [Key(4)] public string? Description { get; init; }
    [Key(5)] public required IReadOnlyList<AccessTenantRole> TenantRoles { get; init; }
    /// <summary>Repositories the group has a role on, including repositories the caller cannot see.</summary>
    [Key(6)] public required int RepositoryCount { get; init; }
    [Key(7)] public required AccessGroupSource Source { get; init; }
    /// <summary>The sign-in connection of a claims group, with its name; a removed connection keeps its name.</summary>
    [Key(8)] public Guid? SourceConnectionId { get; init; }
    [Key(9)] public string? SourceConnectionName { get; init; }
    /// <summary>The provisioning directory of a directory group, which alone names it and changes its members.</summary>
    [Key(10)] public ManagingDirectory? SourceDirectory { get; init; }
}

/// <summary>A group with its bindings. Resource bindings name only resources the caller can identify and count the others.</summary>
[Operation("access.groups.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsRead)]
[MessagePackObject]
public sealed record GetGroupRequest : IOperation<GetGroupResponse>
{
    [Key(0)] public required Guid GroupId { get; init; }
    public void Validate() => GroupRules.Group(GroupId);
}

[MessagePackObject]
public sealed record GetGroupResponse
{
    [Key(0)] public required GroupSummary Group { get; init; }
    [Key(1)] public required IReadOnlyList<AccessTenantRole> TenantRoles { get; init; }
    [Key(2)] public required IReadOnlyList<GroupRepositoryBinding> RepositoryBindings { get; init; }
    [Key(3)] public required int HiddenRepositoryBindingCount { get; init; }
    /// <summary>The tenant access revision repository access changes are made against.</summary>
    [Key(4)] public required long AccessRevision { get; init; }
    /// <summary>The claim values of a claims group, in ordinal order; empty for a manual group.</summary>
    [Key(5)] public IReadOnlyList<string> ClaimValues { get; init; } = [];
    /// <summary>A pending offer of the group to a provisioning directory, whose first write to the group takes it over.</summary>
    [Key(6)] public GroupHandover? Handover { get; init; }
}

[MessagePackObject]
public sealed record GroupHandover
{
    [Key(0)] public required ManagingDirectory Directory { get; init; }
    [Key(1)] public required AccessScimHandoverMatch Match { get; init; }
    [Key(2)] public required DateTimeOffset CreatedAt { get; init; }
}

[MessagePackObject]
public sealed record GroupRepositoryBinding
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required AccessRepositoryRole Role { get; init; }
}

/// <summary>Members of a group, including suspended ones, in directory order: lowercased name, then ID, unnamed members last.</summary>
[Operation("access.groups.members.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsRead)]
[MessagePackObject]
public sealed record ListGroupMembersRequest : IOperation<ListGroupMembersResponse>
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public string? Query { get; init; }
    [Key(2)] public string? Cursor { get; init; }
    [Key(3)] public int Limit { get; init; } = 50;
    public void Validate()
    {
        GroupRules.Group(GroupId);
        GroupRules.Page(Query, Cursor, Limit);
    }
}

[MessagePackObject]
public sealed record ListGroupMembersResponse
{
    [Key(0)] public required IReadOnlyList<GroupMemberEntry> Members { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

[MessagePackObject]
public sealed record GroupMemberEntry
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required DirectoryEntryKind Kind { get; init; }
    [Key(2)] public string? Name { get; init; }
    /// <summary>The member's status, as <see cref="MemberSummary.Status"/>.</summary>
    [Key(3)] public required IReadOnlyList<MemberStatus> Status { get; init; }
}

/// <summary>
/// Creates a manual group, or with <see cref="Claims"/> a claims group without members, which each person joins at their next sign-in.
/// </summary>
[Operation("access.groups.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record CreateGroupRequest : IOperation<CreateGroupResponse>
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public string? Description { get; init; }
    [Key(2)] public GroupClaimsSource? Claims { get; init; }
    public void Validate()
    {
        GroupRules.Name(Name);
        GroupRules.Description(Description);
        GroupRules.Claims(Claims);
    }
}

/// <summary>The group's revision and the tenant access revision its creation committed.</summary>
[MessagePackObject]
public sealed record CreateGroupResponse
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required long AccessRevision { get; init; }
}

/// <summary>Replaces the group's name and description.</summary>
[Operation("access.groups.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeGroupRequest : IOperation<ChangeGroupResponse>
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public string? Description { get; init; }
    [Key(3)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        GroupRules.Group(GroupId);
        GroupRules.Name(Name);
        GroupRules.Description(Description);
    }
}

/// <summary>The group's new revision and the tenant access revision its change committed.</summary>
[MessagePackObject]
public sealed record ChangeGroupResponse
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required long AccessRevision { get; init; }
}

/// <summary>
/// Adds and removes members of a manual group. Added actors must be tenant members, and adding requires the caller to hold every permission
/// the group's bindings confer; removing requires only group management. A claims group's members come from sign-in and are refused here.
/// </summary>
[Operation("access.groups.members.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeGroupMembersRequest : IOperation<ChangeGroupMembersResponse>
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public IReadOnlyList<Guid> Add { get; init; } = [];
    [Key(2)] public IReadOnlyList<Guid> Remove { get; init; } = [];
    [Key(3)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        GroupRules.Group(GroupId);
        if (Add is null || Remove is null || Add.Count > GroupRules.MaximumMemberChanges || Remove.Count > GroupRules.MaximumMemberChanges
            || Add.Count + Remove.Count == 0 || Add.Concat(Remove).Any(x => x == Guid.Empty) || Add.Concat(Remove).Distinct().Count() != Add.Count + Remove.Count)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"Add or remove 1–{GroupRules.MaximumMemberChanges} distinct members each, naming each member once.");
    }
}

[MessagePackObject]
public sealed record ChangeGroupMembersResponse
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required long AccessRevision { get; init; }
}

/// <summary>
/// Changes who manages the group's members, keeping its ID, roles and grants. To a claims source (from a manual group, from another connection,
/// or with values removed) the members are cleared and refill at each person's sign-in; adding values to the same connection keeps them.
/// To manual the members stay as a manual list. Moving to a claims source requires every permission the group's bindings confer, like adding
/// members.
/// </summary>
[Operation("access.groups.source.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeGroupSourceRequest : IOperation<ChangeGroupSourceResponse>
{
    [Key(0)] public required Guid GroupId { get; init; }
    /// <summary>The claims source; null makes the group manual.</summary>
    [Key(1)] public GroupClaimsSource? Claims { get; init; }
    [Key(2)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        GroupRules.Group(GroupId);
        GroupRules.Claims(Claims);
    }
}

[MessagePackObject]
public sealed record ChangeGroupSourceResponse
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required long AccessRevision { get; init; }
    [Key(3)] public required int RemovedMemberCount { get; init; }
}

/// <summary>Replaces the group's tenant roles; each added or removed role requires the caller to hold every permission it confers.</summary>
[Operation("access.groups.roles.set", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetGroupRolesRequest : IOperation<SetGroupRolesResponse>
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public IReadOnlyList<AccessTenantRole> Roles { get; init; } = [];
    [Key(2)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        GroupRules.Group(GroupId);
        if (Roles is null || Roles.Distinct().Count() != Roles.Count || Roles.Any(x => !Enum.IsDefined(x)))
            throw new OperationFailure(FailureCode.InvalidArgument, "Name each tenant role once.");
    }
}

[MessagePackObject]
public sealed record SetGroupRolesResponse
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required long AccessRevision { get; init; }
}

[MessagePackObject]
public sealed record GroupRepositoryChange
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required AccessRepositoryRole Role { get; init; }
}

/// <summary>
/// Adds and removes the group's roles on several repositories in one change, which succeeds or fails as a whole. Each added or removed
/// role requires the caller to hold, on that repository, administration plus every permission the role confers. Changing a role is a
/// removal and an addition in one request. Reading the group is the only tenant permission it needs, because repository administrators
/// grant groups access to their repositories.
/// </summary>
[Operation("access.groups.repositories.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsRead, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeGroupRepositoriesRequest : IOperation<ChangeGroupRepositoriesResponse>
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public IReadOnlyList<GroupRepositoryChange> Add { get; init; } = [];
    [Key(2)] public IReadOnlyList<GroupRepositoryChange> Remove { get; init; } = [];
    [Key(3)] public required long ExpectedAccessRevision { get; init; }
    public void Validate()
    {
        GroupRules.Group(GroupId);
        if (Add is null || Remove is null || Add.Count > GroupRules.MaximumRepositoryChanges || Remove.Count > GroupRules.MaximumRepositoryChanges
            || Add.Count + Remove.Count == 0 || ExpectedAccessRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"Add or remove 1–{GroupRules.MaximumRepositoryChanges} repository roles each against a positive access revision.");
        var all = Add.Concat(Remove).ToArray();
        if (all.Any(x => x is null || x.RepositoryId <= 0 || !Enum.IsDefined(x.Role)) || all.Distinct().Count() != all.Length)
            throw new OperationFailure(FailureCode.InvalidArgument, "Name each repository role once, with a positive repository ID and a supported role.");
    }
}

[MessagePackObject]
public sealed record ChangeGroupRepositoriesResponse
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required long AccessRevision { get; init; }
}

/// <summary>
/// Deletes a group with its members, its claim values and every binding it holds. Removing each binding requires the same permissions as removing it
/// directly; deletion fails if the caller cannot remove any of them.
/// </summary>
[Operation("access.groups.delete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.GroupsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record DeleteGroupRequest : IOperation<DeleteGroupResponse>
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate() => GroupRules.Group(GroupId);
}

[MessagePackObject]
public sealed record DeleteGroupResponse
{
    [Key(0)] public required int RemovedMemberCount { get; init; }
    [Key(1)] public required int RemovedTenantRoleCount { get; init; }
    [Key(2)] public required int RemovedRepositoryBindingCount { get; init; }
    [Key(3)] public required long AccessRevision { get; init; }
}
