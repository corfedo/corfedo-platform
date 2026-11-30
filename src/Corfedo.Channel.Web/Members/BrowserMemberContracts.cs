using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of the member reads. Access revisions and repository IDs are decimal strings.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserMemberKind>))]
public enum BrowserMemberKind { User, ServiceAccount }

/// <summary>A tenant role a member holds: directly when the group is null, otherwise through the group.</summary>
public sealed record BrowserMemberTenantRole
{
    public required BrowserGroupTenantRole Role { get; init; }
    public BrowserMemberGroup? Group { get; init; }
}
public sealed record BrowserMemberDetail
{
    public required BrowserMember Member { get; init; }
    public required IReadOnlyList<BrowserMemberTenantRole> TenantRoles { get; init; }
    public required string AccessRevision { get; init; }
}
/// <summary>A repository with the member's direct and group sources on it.</summary>
public sealed record BrowserMemberRepositoryAccess
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<BrowserAccessSource> Sources { get; init; }
}
/// <summary>
/// A member's repository access: sources that apply to every repository, and a page of repositories with direct or group access. Repositories
/// whose access the caller cannot read are counted.
/// </summary>
public sealed record BrowserMemberRepositoryAccessPage
{
    /// <summary>The member's status: none of the access applies unless it is Active.</summary>
    public required IReadOnlyList<BrowserMemberStatus> Status { get; init; }
    public required IReadOnlyList<BrowserAccessSource> Everywhere { get; init; }
    public required IReadOnlyList<BrowserMemberRepositoryAccess> Repositories { get; init; }
    public required int HiddenRepositoryCount { get; init; }
    public string? NextCursor { get; init; }
    public required string AccessRevision { get; init; }
}
