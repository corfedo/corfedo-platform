namespace Corfedo.Data.Entities.Identity;

public enum ActorKind { User, ServiceAccount, System }
public enum ActorState { Active, Disabled }
public enum TenantState { Active, Suspended }
public enum MembershipState { Active, Suspended }
public enum MembershipRole { Member, Administrator }

public sealed class Tenant
{
    public Guid TenantId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>The canonical slug. Each writer of the slug also records it as a permanent alias of this tenant (<see cref="TenantSlug"/>).</summary>
    public string Slug { get; set; } = "";
    public TenantState State { get; set; }
    public BaseRepositoryRole BaseRepositoryRole { get; set; }
}

/// <summary>A slug a tenant has used, including its current slug. Aliases are kept for the tenant's lifetime and never reassigned.</summary>
public sealed class TenantSlug
{
    public string Slug { get; set; } = "";
    public Guid TenantId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Actor
{
    public Guid ActorId { get; set; }
    public ActorKind Kind { get; set; }
    public ActorState State { get; set; }
    public long SecurityRevision { get; set; } = 1;
}

public enum MemberApiKeyPolicy { Inherit, Allowed, Denied }

public sealed class TenantMembership
{
    public MemberApiKeyPolicy PersonalApiKeys { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public MembershipRole Role { get; set; }
    public MembershipState State { get; set; }
    /// <summary>The member's name in this tenant's directory: the service-account name, or the user's identity-provider name. Null when unnamed.</summary>
    public string? DisplayName { get; set; }
    /// <summary>
    /// When the member was removed from the tenant. The row stays because history (conversations, client connections, runs)
    /// references it; the <c>SoftDeletion</c> filter hides it, and admission restores it as a new active Member.
    /// </summary>
    public DateTimeOffset? RemovedAt { get; set; }
    /// <summary>When admission last confirmed or admitted the member at sign-in; null before the member's first sign-in.</summary>
    public DateTimeOffset? LastSignInAt { get; set; }
    /// <summary>The connection of that sign-in; the member's account source.</summary>
    public Guid? LastSignInConnectionId { get; set; }
    /// <summary>
    /// Advances at every restriction and lift of the member's access. Sessions, client connections and API keys record it when issued and
    /// are usable only while it is current, so nothing issued before or during a restriction works after it is lifted.
    /// </summary>
    public long CredentialRevision { get; set; } = 1;
    /// <summary>
    /// The SCIM directory that manages the member's lifecycle and profile; null when Corfedo administrators manage it. A managed member has
    /// effective access only while its directory user is active.
    /// </summary>
    public Guid? SourceDirectoryId { get; set; }

    /// <summary>Advances the credential revision; the caller records the member's access change, which announces it.</summary>
    public void AdvanceCredentialRevision() => CredentialRevision = checked(CredentialRevision + 1);
}

/// <summary>Who manages a group's members: Corfedo administrators, one sign-in connection's groups claim at each sign-in, or one SCIM directory.</summary>
public enum GroupSourceKind { Manual = 0, SignInClaims = 1, Directory = 2 }

public sealed class Group
{
    public Guid GroupId { get; set; }
    public Guid TenantId { get; set; }
    /// <summary>The group's name; setting it sets <see cref="NameKey"/>.</summary>
    public string Name { get; set { field = value; NameKey = KeyOf(value); } } = "";
    /// <summary>
    /// The name lowered with the invariant culture, computed once in .NET: live groups are unique by it in their workspace, and directories look
    /// groups up by it.
    /// </summary>
    public string NameKey { get; private set; } = "";
    /// <summary>What the group is for, shown with its name.</summary>
    public string? Description { get; set; }
    public bool IsDeleted { get; set; }
    public long Revision { get; set; } = 1;
    public GroupSourceKind SourceKind { get; set; }
    /// <summary>The sign-in connection whose groups claim places people in a <see cref="GroupSourceKind.SignInClaims"/> group.</summary>
    public Guid? SourceConnectionId { get; set; }
    /// <summary>The SCIM directory that manages a <see cref="GroupSourceKind.Directory"/> group.</summary>
    public Guid? SourceDirectoryId { get; set; }
    /// <summary>The SCIM <c>externalId</c> of a directory group.</summary>
    public string? ExternalId { get; set; }

    /// <summary>The <see cref="NameKey"/> of a group name.</summary>
    public static string KeyOf(string name) => name.ToLowerInvariant();
}

/// <summary>
/// A groups-claim value that places a person in a claims group, matched exactly. <see cref="SourceKind"/> is always
/// <see cref="GroupSourceKind.SignInClaims"/>; the foreign key over it keeps values on claims groups only.
/// </summary>
public sealed class GroupClaimValue
{
    public Guid TenantId { get; set; }
    public Guid GroupId { get; set; }
    public string ClaimValue { get; set; } = "";
    public GroupSourceKind SourceKind { get; set; } = GroupSourceKind.SignInClaims;
}

public sealed class GroupMember
{
    public Guid TenantId { get; set; }
    public Guid GroupId { get; set; }
    public Guid ActorId { get; set; }
    public Group Group { get; set; } = null!;
}

public sealed class TenantAccessState
{
    public Guid TenantId { get; set; }
    public long Revision { get; set; } = 1;
}

/// <summary>Tenant-bound profile of a ServiceAccount actor.</summary>
public sealed class ServiceAccount
{
    public Guid ActorId { get; set; }
    public Guid TenantId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public Guid CreatedByActorId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public long Revision { get; set; } = 1;
}
