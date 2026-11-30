using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of the group administration contracts. Group and access revisions and repository IDs are decimal strings.

/// <summary>Tenant roles a group can hold. The Administrator membership role is not a role binding.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserGroupTenantRole>))]
public enum BrowserGroupTenantRole { AccessManager, RepositoryAdministrator, RepositoryReader, SecurityManager, AiAdministrator, AuditReader, IntegrationAdministrator }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserGroupRepositoryRole>))]
public enum BrowserGroupRepositoryRole { Reader, Admin, Maintainer, Triage, SecurityReader }
/// <summary>Who manages the members: administrators, a sign-in connection's groups claim at each sign-in, or a provisioning directory.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserGroupSource>))]
public enum BrowserGroupSource { Manual, SignInClaims, Directory }

/// <summary>A claims group's sign-in connection and the claim values that place people in the group, matched exactly.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGroupClaims
{
    public required Guid ConnectionId { get; init; }
    public required IReadOnlyList<string> Values { get; init; }
}

public sealed record BrowserGroupSummary
{
    public required Guid GroupId { get; init; }
    public required string Name { get; init; }
    public required int MemberCount { get; init; }
    public required string Revision { get; init; }
    public string? Description { get; init; }
    public required IReadOnlyList<BrowserGroupTenantRole> TenantRoles { get; init; }
    /// <summary>Repositories the group has a role on, including repositories the caller cannot see.</summary>
    public required int RepositoryCount { get; init; }
    public required BrowserGroupSource Source { get; init; }
    /// <summary>The sign-in connection of a claims group and its name.</summary>
    public Guid? SourceConnectionId { get; init; }
    public string? SourceConnectionName { get; init; }
    /// <summary>The provisioning directory of a directory group, which alone names it and changes its members.</summary>
    public BrowserMemberDirectory? SourceDirectory { get; init; }
}
public sealed record BrowserGroupPage
{
    public required IReadOnlyList<BrowserGroupSummary> Groups { get; init; }
    public string? NextCursor { get; init; }
}
public sealed record BrowserGroupRepositoryBinding
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
    public required BrowserGroupRepositoryRole Role { get; init; }
}
/// <summary>A group with its bindings. Repository bindings name only repositories the caller can identify and count the others.</summary>
public sealed record BrowserGroup
{
    public required BrowserGroupSummary Group { get; init; }
    public required IReadOnlyList<BrowserGroupTenantRole> TenantRoles { get; init; }
    public required IReadOnlyList<BrowserGroupRepositoryBinding> RepositoryBindings { get; init; }
    public required int HiddenRepositoryBindingCount { get; init; }
    /// <summary>The workspace access revision repository access changes are made against.</summary>
    public required string AccessRevision { get; init; }
    /// <summary>A claims group's claim values; empty for a manual group.</summary>
    public required IReadOnlyList<string> ClaimValues { get; init; }
    /// <summary>A pending offer of the group to a provisioning directory, whose first write to the group takes it over.</summary>
    public BrowserGroupHandover? Handover { get; init; }
}
public sealed record BrowserGroupHandover
{
    public required BrowserMemberDirectory Directory { get; init; }
    public required BrowserScimHandoverMatch Match { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}
/// <summary>A group member; a null name renders as an unnamed account.</summary>
public sealed record BrowserGroupMember
{
    public required Guid ActorId { get; init; }
    public required BrowserDirectoryKind Kind { get; init; }
    public string? Name { get; init; }
    public required IReadOnlyList<BrowserMemberStatus> Status { get; init; }
}
public sealed record BrowserGroupMemberPage
{
    public required IReadOnlyList<BrowserGroupMember> Members { get; init; }
    public string? NextCursor { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGroupCreate
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    /// <summary>Creates a claims group without members; people join at their next sign-in.</summary>
    public BrowserGroupClaims? Claims { get; init; }
}
/// <summary>
/// Changes who manages the members. A claims source clears the members, except when it only adds values to the same connection; manual keeps
/// them. A null claims source makes the group manual.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGroupSourceChange
{
    public BrowserGroupClaims? Claims { get; init; }
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserGroupSourceChanged
{
    public required Guid GroupId { get; init; }
    public required string Revision { get; init; }
    public required string AccessRevision { get; init; }
    public required int RemovedMemberCount { get; init; }
}
/// <summary>Replaces the group's name and description; a null description removes it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGroupChange
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required string ExpectedRevision { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGroupMembersChange
{
    public IReadOnlyList<Guid> Add { get; init; } = [];
    public IReadOnlyList<Guid> Remove { get; init; } = [];
    public required string ExpectedRevision { get; init; }
}
/// <summary>Replaces the group's tenant roles.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGroupRolesSet
{
    public required IReadOnlyList<BrowserGroupTenantRole> Roles { get; init; }
    public required string ExpectedRevision { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGroupRepositoryChange
{
    public required string RepositoryId { get; init; }
    public required BrowserGroupRepositoryRole Role { get; init; }
}
/// <summary>Adds and removes the group's roles on several repositories in one change that succeeds or fails as a whole.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGroupRepositoriesChange
{
    public IReadOnlyList<BrowserGroupRepositoryChange> Add { get; init; } = [];
    public IReadOnlyList<BrowserGroupRepositoryChange> Remove { get; init; } = [];
    public required string ExpectedAccessRevision { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGroupDelete
{
    public required string ExpectedRevision { get; init; }
}
/// <summary>The group's revision and the tenant access revision a group change committed.</summary>
public sealed record BrowserGroupChanged
{
    public required Guid GroupId { get; init; }
    public required string Revision { get; init; }
    public required string AccessRevision { get; init; }
}
public sealed record BrowserGroupDeleted
{
    public required int RemovedMemberCount { get; init; }
    public required int RemovedTenantRoleCount { get; init; }
    public required int RemovedRepositoryBindingCount { get; init; }
    public required string AccessRevision { get; init; }
}
