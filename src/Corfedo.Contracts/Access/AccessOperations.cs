using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Access;

[Operation("access.tenant.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record GetTenantAccessRequest : IOperation<GetTenantAccessResponse>;

[MessagePackObject]
public sealed record GetTenantAccessResponse
{
    [Key(0)] public required TenantAccessSnapshot Access { get; init; }
    // Whether the caller may request search diagnostics.
    [Key(1)] public bool SearchDiagnosticsAllowed { get; init; }
    // The tenant setting; present when the caller may change it.
    [Key(2)] public TenantSearchDiagnostics? SearchDiagnostics { get; init; }
    [Key(3)] public required AccessBaseRepositoryRole BaseRepositoryRole { get; init; }
    // Repository permissions the caller holds on at least one repository.
    [Key(4)] public RepositoryPermissions RepositoryPermissions { get; init; }
    // Whether audit readers see network addresses; present when the caller may change it.
    [Key(7)] public bool? ShowNetworkAddresses { get; init; }
    // Credential masking; present when the caller may change it.
    [Key(8)] public TenantCredentialMasking? CredentialMasking { get; init; }
    // The deployment's audit retention; present when the caller may change settings.
    [Key(9)] public TenantAuditRetention? AuditRetention { get; init; }
}

/// <summary>How long the deployment keeps the activity log; no retention keeps it indefinitely.</summary>
[MessagePackObject]
public sealed record TenantAuditRetention
{
    [Key(0)] public TimeSpan? Retention { get; init; }
}

/// <summary>Whether builds mask credentials (the effective value) and whether the installation forces masking on.</summary>
[MessagePackObject]
public sealed record TenantCredentialMasking
{
    [Key(0)] public required bool Enabled { get; init; }
    [Key(1)] public required bool Forced { get; init; }
}

// Who may request search diagnostics: nobody, holders of SearchDiagnosticsRead, or every member.
public enum TenantSearchDiagnostics { None, Administrators, Everyone }

[Operation("access.tenant.search_diagnostics.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SettingsWrite)]
[MessagePackObject]
public sealed record ChangeSearchDiagnosticsRequest : IOperation<ChangeSearchDiagnosticsResponse>
{
    [Key(0)] public required TenantSearchDiagnostics Setting { get; init; }

    public void Validate()
    {
        if (!Enum.IsDefined(Setting))
            throw new OperationFailure(FailureCode.InvalidArgument, "Unknown search diagnostics setting.");
    }
}

[MessagePackObject]
public sealed record ChangeSearchDiagnosticsResponse
{
    [Key(0)] public required TenantSearchDiagnostics Setting { get; init; }
}

/// <summary>Changes whether holders of AuditRead see the network addresses of audit entries.</summary>
[Operation("access.tenant.network_addresses.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SettingsWrite)]
[MessagePackObject]
public sealed record ChangeNetworkAddressesRequest : IOperation<ChangeNetworkAddressesResponse>
{
    [Key(0)] public required bool Show { get; init; }
}

[MessagePackObject]
public sealed record ChangeNetworkAddressesResponse
{
    [Key(0)] public required bool Show { get; init; }
}

/// <summary>
/// Changes whether builds mask credentials found in code; repositories are rebuilt with the new value. Turning masking off fails while the
/// installation forces it on.
/// </summary>
[Operation("access.tenant.credential_masking.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SettingsWrite)]
[MessagePackObject]
public sealed record ChangeCredentialMaskingRequest : IOperation<ChangeCredentialMaskingResponse>
{
    [Key(0)] public required bool Enabled { get; init; }
}

[MessagePackObject]
public sealed record ChangeCredentialMaskingResponse
{
    [Key(0)] public required bool Enabled { get; init; }
}

public enum AccessMemberRole { Member, Administrator }
public enum AccessMemberState { Active, Suspended }

[Operation("access.members.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.MembersWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeMembershipRequest : IOperation<ChangeMembershipResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required AccessMemberRole Role { get; init; }
    [Key(2)] public required AccessMemberState State { get; init; }
    [Key(3)] public required long ExpectedAccessRevision { get; init; }

    public void Validate()
    {
        if (ActorId == Guid.Empty || ExpectedAccessRevision < 1 || !Enum.IsDefined(Role) || !Enum.IsDefined(State))
            throw new OperationFailure(FailureCode.InvalidArgument, "A member, role, state and positive expected revision are required.");
    }
}

[MessagePackObject]
public sealed record ChangeMembershipResponse
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required AccessMemberRole Role { get; init; }
    [Key(2)] public required AccessMemberState State { get; init; }
    [Key(3)] public required long AccessRevision { get; init; }
}

/// <summary>How workspace admission treated the signed-in actor.</summary>
public enum AccessAdmission
{
    /// <summary>The connection's admission conditions held; the actor became an active member.</summary>
    Admitted,
    /// <summary>The actor already is an active member.</summary>
    Member,
    /// <summary>The actor's membership is suspended and stays suspended.</summary>
    Suspended,
    /// <summary>The actor has no membership and the sign-in did not satisfy the connection's admission conditions.</summary>
    NotAdmitted,
    /// <summary>The actor is a member, and the directory that manages the membership deactivated its user.</summary>
    DirectoryDeactivated,
    /// <summary>The actor is a member, and a directory that requires provisioning has no user for them.</summary>
    NotProvisioned,
    /// <summary>The membership was removed when the directory deleted its user; only the directory provisions the person again.</summary>
    RemovedByDirectory
}

/// <summary>
/// A member's status in the workspace: Active with effective access, otherwise what withholds it: the local suspension, deactivation by the
/// managing directory, a directory that requires provisioning without a user for the member, or the disabled account.
/// </summary>
public enum MemberStatus { Active, Suspended, DirectoryDeactivated, NotProvisioned, AccountDisabled }

/// <summary>
/// Admits the caller to the workspace after sign-in. The input is the caller's browser session: the connection it signed in through and the
/// claims it recorded, evaluated against that connection's working admission conditions. The issuer invokes it on the Issuer channel when it
/// completes a sign-in.
/// </summary>
[Operation("access.membership.admit", PlatformRole.Gateway)]
[Expose(PlatformRole.Issuer)]
[RequiresActor]
[MessagePackObject]
public sealed record AdmitMembershipRequest : IOperation<AdmitMembershipResponse>
{
    public override string ToString() => "Admit to workspace";
}

[MessagePackObject]
public sealed record AdmitMembershipResponse
{
    [Key(0)] public required AccessAdmission Admission { get; init; }
    [Key(1)] public required long AccessRevision { get; init; }
}

/// <summary>
/// Removes a member from the workspace: the membership, group memberships, grants, tenant roles, personal API keys, client connections and
/// consents in the workspace, and ends the member's sessions there.
/// </summary>
[Operation("access.members.remove", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.MembersWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RemoveMemberRequest : IOperation<RemoveMemberResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required long ExpectedAccessRevision { get; init; }

    public void Validate()
    {
        if (ActorId == Guid.Empty || ExpectedAccessRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A member and positive expected revision are required.");
    }
}

[MessagePackObject]
public sealed record RemoveMemberResponse
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required long AccessRevision { get; init; }
}

/// <summary>
/// Allows a removed member whose local suspension keeps them out to rejoin: the membership stays removed and its state becomes active, so a
/// later sign-in may readmit the person under the connection's admission conditions.
/// </summary>
[Operation("access.members.allow_rejoin", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.MembersWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record AllowMemberRejoinRequest : IOperation<AllowMemberRejoinResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required long ExpectedAccessRevision { get; init; }

    public void Validate()
    {
        if (ActorId == Guid.Empty || ExpectedAccessRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A member and positive expected revision are required.");
    }
}

[MessagePackObject]
public sealed record AllowMemberRejoinResponse
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required long AccessRevision { get; init; }
}

/// <summary>
/// Published when a member is removed from a tenant; areas holding state of that member in the tenant remove what was issued before the
/// removal. <see cref="CredentialRevision"/> is the member's credential revision the removal advanced to: state recorded at a lower revision
/// predates the removal, so a late or repeated delivery after the member rejoined leaves what the member has since gained. Null for an event
/// without the revision, which removes all of the member's state.
/// </summary>
[Message("access.membership_removed")]
public sealed record MembershipRemoved : IEvent
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public long? CredentialRevision { get; init; }
}

/// <summary>Changes the tenant's canonical slug. Every previous slug stays a permanent alias of this tenant.</summary>
[Operation("access.tenant.slug.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SettingsWrite)]
[MessagePackObject]
public sealed record ChangeTenantSlugRequest : IOperation<ChangeTenantSlugResponse>
{
    [Key(0)] public required string Slug { get; init; }

    public void Validate() => TenantSlugs.Validate(Slug);
}

[MessagePackObject]
public sealed record ChangeTenantSlugResponse
{
    [Key(0)] public required string Slug { get; init; }
}
