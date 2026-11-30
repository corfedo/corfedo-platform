using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Access;

/// <summary>
/// A SCIM directory's lifecycle: a draft stages users only; a syncing directory manages memberships and groups; a required one also denies
/// covered members it has not provisioned; a detached one refuses requests and is kept for audit.
/// </summary>
public enum AccessScimState { Draft = 0, Syncing = 1, Required = 2, Detached = 3 }

public static class ProvisioningRules
{
    /// <summary>The longest a rotated-out credential keeps working.</summary>
    public static readonly TimeSpan MaximumRotationOverlap = TimeSpan.FromDays(30);
    /// <summary>The most recently seen problems a directory keeps.</summary>
    public const int KeptProblems = 20;

    /// <summary>The SCIM base path of a directory on its workspace's host.</summary>
    public static string BasePath(Guid directoryId) => "/scim/v2/" + directoryId.ToString("D") + "/";

    public static void Directory(Guid directoryId)
    {
        if (directoryId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A provisioning directory is required.");
    }
}

[MessagePackObject]
public sealed record ScimCredentialSummary
{
    [Key(0)] public required Guid CredentialId { get; init; }
    [Key(1)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(2)] public DateTimeOffset? ExpiresAt { get; init; }
    [Key(3)] public DateTimeOffset? RevokedAt { get; init; }
    [Key(4)] public DateTimeOffset? LastUsedAt { get; init; }
}

/// <summary>Why Corfedo refused a directory's change.</summary>
public enum AccessScimProblemCause
{
    Malformed = 0,
    TooLarge = 1,
    InvalidValue = 2,
    IdentityKeyMissing = 3,
    IdentityKeyChanged = 4,
    UserNameTaken = 5,
    ExternalIdTaken = 6,
    ServiceAccount = 7,
    ProvisionedElsewhere = 8,
    NotFound = 9,
    UnknownMember = 10,
    ObjectIdMismatch = 11,
    GroupNameTaken = 12
}

/// <summary>Whether a SCIM change was a Users or a Groups request.</summary>
public enum AccessScimResourceKind { User = 1, Group = 2 }

/// <summary>
/// A problem with the directory's changes that no later success has resolved: its cause, the user or group, how often and when it happened, and the last
/// failed request. Method <c>APPLY</c> is the application of a staged user once the directory syncs.
/// </summary>
[MessagePackObject]
public sealed record ScimRequestProblemSummary
{
    [Key(0)] public required AccessScimProblemCause Cause { get; init; }
    [Key(1)] public required AccessScimResourceKind ResourceKind { get; init; }
    [Key(2)] public Guid? ResourceId { get; init; }
    [Key(3)] public string? SubjectName { get; init; }
    [Key(4)] public required long Count { get; init; }
    [Key(5)] public required DateTimeOffset FirstAt { get; init; }
    [Key(6)] public required DateTimeOffset LastAt { get; init; }
    [Key(7)] public required string Method { get; init; }
    [Key(8)] public required string Path { get; init; }
    [Key(9)] public required int Status { get; init; }
    [Key(10)] public string? ScimType { get; init; }
    [Key(11)] public required string Detail { get; init; }
}

/// <summary>The latest proof sign-in: who signed in, the identity key it resolved to and whether a live directory user has that key.</summary>
[MessagePackObject]
public sealed record ScimProofAttempt
{
    [Key(0)] public required DateTimeOffset At { get; init; }
    [Key(1)] public required Guid ByActorId { get; init; }
    [Key(2)] public required string Subject { get; init; }
    [Key(3)] public required bool Matched { get; init; }
}

/// <summary>
/// A connection's live directory with what the IdP has pushed so far. Counts are observed, never a claim that a synchronization finished:
/// directory users (live, of which staged and inactive), members the directory manages, and members whose identity lies in the directory's
/// population without a live directory user (not provisioned while the directory is Required).
/// </summary>
[MessagePackObject]
public sealed record ScimDirectorySummary
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required Guid ConnectionId { get; init; }
    [Key(2)] public required AccessSignInTemplate Preset { get; init; }
    [Key(3)] public required AccessScimState State { get; init; }
    [Key(4)] public required long Revision { get; init; }
    [Key(5)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(6)] public DateTimeOffset? ProvenAt { get; init; }
    [Key(7)] public Guid? ProvenByActorId { get; init; }
    /// <summary>Whether the proof was made at the connection's current identity revision.</summary>
    [Key(8)] public required bool ProofCurrent { get; init; }
    [Key(9)] public required IReadOnlyList<ScimCredentialSummary> Credentials { get; init; }
    [Key(10)] public required int Users { get; init; }
    [Key(11)] public required int StagedUsers { get; init; }
    [Key(12)] public required int InactiveUsers { get; init; }
    [Key(13)] public required int ManagedMembers { get; init; }
    [Key(14)] public required int UnprovisionedMembers { get; init; }
    [Key(15)] public DateTimeOffset? LastRequestAt { get; init; }
    /// <summary>The problems no later success has resolved, most recently seen first.</summary>
    [Key(16)] public required IReadOnlyList<ScimRequestProblemSummary> Problems { get; init; }
    /// <summary>Whether a directory manages every active administrator of the workspace.</summary>
    [Key(17)] public required bool ManagesEveryAdministrator { get; init; }
    [Key(18)] public ScimProofAttempt? LastProof { get; init; }
    /// <summary>The workspace's groups offered to the directory, which its first write to each takes over.</summary>
    [Key(19)] public required IReadOnlyList<ScimGroupHandoverSummary> Handovers { get; init; }
}

/// <summary>
/// How a pending handover matches the IdP's group: by the Entra ID group object ID that a claims group of the directory's connection carries as
/// its only claim value, which the IdP sends as the group's <c>externalId</c>; or by name, which the administrator confirmed.
/// </summary>
public enum AccessScimHandoverMatch { ObjectId = 0, Name = 1 }

[MessagePackObject]
public sealed record ScimGroupHandoverSummary
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required string GroupName { get; init; }
    [Key(2)] public required AccessScimHandoverMatch Match { get; init; }
    /// <summary>The group object ID an object-ID match expects as the SCIM <c>externalId</c>.</summary>
    [Key(3)] public string? ExternalId { get; init; }
    [Key(4)] public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>The connection's live directory, if any.</summary>
[Operation("access.provisioning.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInRead)]
[MessagePackObject]
public sealed record GetScimDirectoryRequest : IOperation<GetScimDirectoryResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    public void Validate() => SignInRules.Connection(ConnectionId);
}

[MessagePackObject]
public sealed record GetScimDirectoryResponse
{
    [Key(0)] public ScimDirectorySummary? Directory { get; init; }
}

/// <summary>
/// Creates a draft directory for an enabled or disabled connection, with the connection template as its preset and the working revision's
/// issuer and subject mapping as its population. An Entra ID connection needs the object-ID mapping and a tenant-specific issuer; the
/// Google Workspace and bundled templates have no preset. Requires an administrator.
/// </summary>
[Operation("access.provisioning.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record CreateScimDirectoryRequest : IOperation<CreateScimDirectoryResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    public void Validate() => SignInRules.Connection(ConnectionId);
}

[MessagePackObject]
public sealed record CreateScimDirectoryResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessScimState State { get; init; }
}

/// <summary>
/// Creates a directory credential and returns its token once. Existing unexpired credentials keep working until
/// <see cref="PreviousExpiresIn"/> from now (rotation); without it the directory must have no working credential. Requires an administrator.
/// </summary>
[Operation("access.provisioning.credential.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record CreateScimCredentialRequest : IOperation<CreateScimCredentialResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public TimeSpan? PreviousExpiresIn { get; init; }
    public void Validate()
    {
        ProvisioningRules.Directory(DirectoryId);
        if (PreviousExpiresIn is { } overlap && (overlap < TimeSpan.Zero || overlap > ProvisioningRules.MaximumRotationOverlap))
            throw new OperationFailure(FailureCode.InvalidArgument, "A rotated credential keeps working for at most 30 days.");
    }
}

[MessagePackObject]
public sealed record CreateScimCredentialResponse
{
    [Key(0)] public required Guid CredentialId { get; init; }
    /// <summary>The bearer token; shown once and never stored.</summary>
    [Key(1)] public required string Token { get; init; }
}

/// <summary>Revokes a directory credential at once. Requires an administrator.</summary>
[Operation("access.provisioning.credential.revoke", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RevokeScimCredentialRequest : IOperation<RevokeScimCredentialResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required Guid CredentialId { get; init; }
    public void Validate()
    {
        ProvisioningRules.Directory(DirectoryId);
        if (CredentialId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A credential is required.");
    }
}

[MessagePackObject]
public sealed record RevokeScimCredentialResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessScimState State { get; init; }
}

/// <summary>
/// Starts a proof of a directory's identity mapping: a test sign-in through the linked connection's working revision by a person the IdP has
/// provisioned. Requires an administrator; the response names the revision the sign-in goes through.
/// </summary>
[Operation("access.provisioning.proof.start", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite)]
[MessagePackObject]
public sealed record StartScimProofRequest : IOperation<StartScimProofResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    public void Validate() => ProvisioningRules.Directory(DirectoryId);
}

[MessagePackObject]
public sealed record StartScimProofResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long WorkingRevision { get; init; }
}

/// <summary>
/// Records the proof sign-in's result. It proves the mapping when the identity key it resolved to equals a live directory user's subject;
/// either way it is kept as the directory's latest proof attempt. The issuer invokes it for the administrator who started the sign-in.
/// </summary>
[Operation("access.provisioning.proof.record", PlatformRole.Gateway)]
[Expose(PlatformRole.Issuer)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RecordScimProofRequest : IOperation<RecordScimProofResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required Guid ConnectionId { get; init; }
    [Key(2)] public required long Revision { get; init; }
    [Key(3)] public required string Subject { get; init; }
    public void Validate()
    {
        ProvisioningRules.Directory(DirectoryId);
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(Revision);
        if (string.IsNullOrEmpty(Subject) || Subject.Length > 512)
            throw new OperationFailure(FailureCode.InvalidArgument, "A subject is required.");
    }
}

[MessagePackObject]
public sealed record RecordScimProofResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessScimState State { get; init; }
    [Key(3)] public required bool Matched { get; init; }
}

/// <summary>
/// Moves a directory between Draft, Syncing and Required at its expected revision. Leaving Draft requires a current proof and applies the
/// staged users. Turning on Required confirms the covered members without a directory user (<see cref="GetScimCoverageRequest"/>) at
/// <see cref="ExpectedAccessRevision"/>: their credentials are revoked, and no administrator may be left unable to sign in. Returning to
/// Syncing lets those members in again with a fresh sign-in. Requires an administrator.
/// </summary>
[Operation("access.provisioning.state.set", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetScimDirectoryStateRequest : IOperation<SetScimDirectoryStateResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required AccessScimState State { get; init; }
    /// <summary>The access revision at which the administrator saw the members Required keeps out; required to turn on Required.</summary>
    [Key(3)] public long? ExpectedAccessRevision { get; init; }
    public void Validate()
    {
        ProvisioningRules.Directory(DirectoryId);
        SignInRules.Revision(ExpectedRevision);
        if (State is not (AccessScimState.Syncing or AccessScimState.Required))
            throw new OperationFailure(FailureCode.InvalidArgument, "A directory is set to Syncing or Required.");
        if (State == AccessScimState.Required && ExpectedAccessRevision is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "Requiring provisioning confirms the members it keeps out at an access revision.");
    }
}

/// <summary>
/// The members a directory covers (an identity in its population) that have no live directory user of it: those Required keeps out, listed
/// before it is turned on and while it is on. Requires an administrator.
/// </summary>
[Operation("access.provisioning.coverage.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInRead)]
[MessagePackObject]
public sealed record GetScimCoverageRequest : IOperation<GetScimCoverageResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    public void Validate() => ProvisioningRules.Directory(DirectoryId);
}

[MessagePackObject]
public sealed record GetScimCoverageResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    /// <summary>The access revision the list was read at, which turning on Required confirms.</summary>
    [Key(1)] public required long AccessRevision { get; init; }
    [Key(2)] public required IReadOnlyList<ScimListedMember> Members { get; init; }
}

[MessagePackObject]
public sealed record ScimListedMember
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public string? DisplayName { get; init; }
    [Key(2)] public required bool Administrator { get; init; }
}

/// <summary>
/// What detaching a directory changes, listed for its confirmation at <see cref="GetScimDetachmentResponse.AccessRevision"/>: members the
/// directory deactivated become suspended in Corfedo, members Required keeps out regain access, members the directory deleted stay
/// removed and become suspended, and the directory's groups become manual. Requires an administrator.
/// </summary>
[Operation("access.provisioning.detachment.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInRead)]
[MessagePackObject]
public sealed record GetScimDetachmentRequest : IOperation<GetScimDetachmentResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    public void Validate() => ProvisioningRules.Directory(DirectoryId);
}

[MessagePackObject]
public sealed record GetScimDetachmentResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    /// <summary>The access revision the lists were read at, which the detachment confirms.</summary>
    [Key(1)] public required long AccessRevision { get; init; }
    /// <summary>The members the directory manages, which Corfedo administrators manage afterwards.</summary>
    [Key(2)] public required int ManagedMembers { get; init; }
    [Key(3)] public required IReadOnlyList<ScimListedMember> Suspended { get; init; }
    [Key(4)] public required IReadOnlyList<ScimListedMember> Restored { get; init; }
    [Key(5)] public required IReadOnlyList<ScimListedMember> Removed { get; init; }
    [Key(6)] public required IReadOnlyList<ScimDetachedGroup> Groups { get; init; }
}

[MessagePackObject]
public sealed record ScimDetachedGroup
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required string Name { get; init; }
}

/// <summary>
/// Detaches a directory at its expected revision, confirming the lists of <see cref="GetScimDetachmentRequest"/> at
/// <see cref="ExpectedAccessRevision"/>: its credentials are revoked, its members and groups pass to Corfedo administrators, and its users
/// end, staying for audit. No administrator may be left unable to sign in. Requires an administrator.
/// </summary>
[Operation("access.provisioning.detach", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record DetachScimDirectoryRequest : IOperation<DetachScimDirectoryResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required long ExpectedAccessRevision { get; init; }
    public void Validate()
    {
        ProvisioningRules.Directory(DirectoryId);
        SignInRules.Revision(ExpectedRevision);
    }
}

[MessagePackObject]
public sealed record DetachScimDirectoryResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required long AccessRevision { get; init; }
}

[MessagePackObject]
public sealed record SetScimDirectoryStateResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessScimState State { get; init; }
    [Key(3)] public required long AccessRevision { get; init; }
}

/// <summary>
/// Offers an existing manual or claims group to a directory that is not detached: the directory's group lookups find it, and its first write to
/// the group takes the group over in place, which deletes its claim values and replaces its members with the directory's. A claims group of the
/// directory's Entra ID connection with one claim value matches by that object ID; any other group by name. One pending handover per group.
/// Requires an administrator.
/// </summary>
[Operation("access.provisioning.handover.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record CreateScimGroupHandoverRequest : IOperation<CreateScimGroupHandoverResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required Guid GroupId { get; init; }
    public void Validate()
    {
        ProvisioningRules.Directory(DirectoryId);
        if (GroupId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A group is required.");
    }
}

[MessagePackObject]
public sealed record CreateScimGroupHandoverResponse
{
    [Key(0)] public required ScimGroupHandoverSummary Handover { get; init; }
}

/// <summary>Withdraws a pending handover of a group to a directory. Requires an administrator.</summary>
[Operation("access.provisioning.handover.delete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record DeleteScimGroupHandoverRequest : IOperation<DeleteScimGroupHandoverResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required Guid GroupId { get; init; }
    public void Validate()
    {
        ProvisioningRules.Directory(DirectoryId);
        if (GroupId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A group is required.");
    }
}

[MessagePackObject]
public sealed record DeleteScimGroupHandoverResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required Guid GroupId { get; init; }
}
