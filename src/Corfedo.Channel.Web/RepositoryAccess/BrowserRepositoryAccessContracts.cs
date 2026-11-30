using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of repository access administration. Access revisions and repository IDs are decimal strings.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserBaseRepositoryRole>))]
public enum BrowserBaseRepositoryRole { None, Reader }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAccessSubjectKind>))]
public enum BrowserAccessSubjectKind { User, ServiceAccount, Group }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAccessSourceKind>))]
public enum BrowserAccessSourceKind { Administrator, BaseRole, Direct, Group, TenantRole, GroupTenantRole }

/// <summary>A user, service account or group; a null name renders as an unnamed account.</summary>
public sealed record BrowserAccessSubject
{
    public required BrowserAccessSubjectKind Kind { get; init; }
    public required Guid Id { get; init; }
    public string? Name { get; init; }
}
public sealed record BrowserRepositoryBinding
{
    public required BrowserAccessSubject Subject { get; init; }
    public required BrowserGroupRepositoryRole Role { get; init; }
}
public sealed record BrowserRepositoryTenantRoleBinding
{
    public required BrowserAccessSubject Subject { get; init; }
    public required BrowserGroupTenantRole Role { get; init; }
}
/// <summary>Who has access to a repository and through what. Lists hold at most 500 entries; the counts include the rest.</summary>
public sealed record BrowserRepositoryAccess
{
    public required string RepositoryId { get; init; }
    public required string AccessRevision { get; init; }
    public required IReadOnlyList<BrowserRepositoryBinding> Bindings { get; init; }
    public required int BindingCount { get; init; }
    public required IReadOnlyList<BrowserRepositoryTenantRoleBinding> TenantRoleBindings { get; init; }
    public required int TenantRoleBindingCount { get; init; }
    public required int AdministratorCount { get; init; }
    public required BrowserBaseRepositoryRole BaseRole { get; init; }
}
/// <summary>A user or group binding; service-account access is edited on the service account.</summary>
public sealed record BrowserRepositoryBindingChange
{
    public required BrowserAccessSubjectKind Kind { get; init; }
    public required Guid Id { get; init; }
    public required BrowserGroupRepositoryRole Role { get; init; }
}
public sealed record BrowserRepositoryAccessChange
{
    public IReadOnlyList<BrowserRepositoryBindingChange> Add { get; init; } = [];
    public IReadOnlyList<BrowserRepositoryBindingChange> Remove { get; init; } = [];
    public required string ExpectedAccessRevision { get; init; }
}
public sealed record BrowserRepositoryAccessChanged
{
    public required string RepositoryId { get; init; }
    public required string AccessRevision { get; init; }
}
public sealed record BrowserAccessSource
{
    public required BrowserAccessSourceKind Kind { get; init; }
    public BrowserGroupRepositoryRole? RepositoryRole { get; init; }
    public BrowserGroupTenantRole? TenantRole { get; init; }
    public BrowserAccessSubject? Group { get; init; }
}
/// <summary>
/// Every source of one member's access to a repository. A member whose status is not Active has none in effect; the sources show what
/// restoring the member's access brings back.
/// </summary>
public sealed record BrowserRepositoryAccessExplanation
{
    public required BrowserAccessSubject Member { get; init; }
    public required IReadOnlyList<BrowserMemberStatus> Status { get; init; }
    public required IReadOnlyList<BrowserAccessSource> Sources { get; init; }
    public required string AccessRevision { get; init; }
}
public sealed record BrowserBaseRepositoryRoleSet
{
    public required BrowserBaseRepositoryRole Role { get; init; }
    public required string ExpectedAccessRevision { get; init; }
}
public sealed record BrowserBaseRepositoryRoleChanged
{
    public required BrowserBaseRepositoryRole Role { get; init; }
    public required string AccessRevision { get; init; }
}
