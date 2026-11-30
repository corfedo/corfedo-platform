using System.ComponentModel.DataAnnotations.Schema;

namespace Corfedo.Data.Entities.Identity;

/// <summary>How a sign-in connection derives the subject value of an external identity from the ID token.</summary>
public enum SignInSubjectMapping
{
    /// <summary>The <c>sub</c> claim.</summary>
    Subject,
    /// <summary>Entra ID's <c>oid</c> claim scoped by its <c>tid</c> claim, stored as <c>{tid}/{oid}</c>.</summary>
    EntraObjectId
}

/// <summary>An upstream identity: the issuer, the connection's subject mapping and the subject value it produced.</summary>
public sealed class ExternalIdentity
{
    public string Issuer { get; set; } = "";
    public SignInSubjectMapping SubjectMapping { get; set; }
    public string Subject { get; set; } = "";
    public Guid ActorId { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    /// <summary>
    /// The last time an authentication proved the identity: a sign-in or a test sign-in through a connection with its issuer and mapping.
    /// Null for an identity created without one, such as by provisioning. The administrator safeguard counts only proven identities.
    /// </summary>
    public DateTimeOffset? VerifiedAt { get; set; }
}

public enum SignInConnectionState { Draft, Tested, Enabled, Disabled, Removed }
public enum SignInTemplate { Generic, EntraId, Okta, GoogleWorkspace, Bundled, Authentik }

/// <summary>
/// A workspace's OIDC sign-in connection. A connection with a <see cref="ManagedKey"/> is managed by deployment configuration. The working
/// revision serves sign-in; the candidate revision holds unactivated edits. <see cref="IdentityRevision"/> advances when activation changes
/// the issuer, client ID or subject mapping, which ends the sessions and client connections authenticated through the connection.
/// The last test sign-in of a candidate is recorded in the <c>Test*</c> columns. A removed connection keeps its row and name, without revisions
/// or test result, so sessions, members' account source and setup keep referencing it.
/// </summary>
public sealed class SignInConnection
{
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public string? ManagedKey { get; set; }
    public string Name { get; set; } = "";
    public SignInConnectionState State { get; set; }
    public long Revision { get; set; } = 1;
    public long? WorkingRevision { get; set; }
    public long? CandidateRevision { get; set; }
    /// <summary>The highest configuration revision number issued for this connection.</summary>
    public long LastConfigurationRevision { get; set; }
    public long IdentityRevision { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public long? TestRevision { get; set; }
    public DateTimeOffset? TestedAt { get; set; }
    public Guid? TesterActorId { get; set; }
    public string? TestSubject { get; set; }
    public string? TestEmail { get; set; }
    public string? TestDisplayName { get; set; }
    /// <summary>The actor the tested identity already belongs to, if any.</summary>
    public Guid? TestActorId { get; set; }
    public bool TestAdmitted { get; set; }
    /// <summary>Whether the tested identity belongs to an active administrator of the workspace.</summary>
    public bool TestKeepsAdministrator { get; set; }
    /// <summary>The claims groups of this connection the tested identity would join; null when the candidate has no groups claim.</summary>
    public Guid[]? TestGroupIds { get; set; }
    /// <summary>Groups-claim values of the tested identity that no group of this connection lists, bounded, for setting up groups.</summary>
    public string[]? TestUnmappedGroupValues { get; set; }
    public SignInGroupsError? TestGroupsError { get; set; }
}

public enum SignInConditionKind
{
    /// <summary>The claim is a string equal to the value.</summary>
    Equals,
    /// <summary>The claim is an array containing the value.</summary>
    Contains
}

/// <summary>What a sign-in through a connection with a groups claim means when the ID token does not carry the claim.</summary>
public enum SignInGroupsAbsence
{
    /// <summary>The person is in no groups; Keycloak omits the claim for a user without groups.</summary>
    NoGroups,
    /// <summary>The sign-in fails.</summary>
    Error
}

/// <summary>Why a groups claim could not be read; a sign-in with such a claim fails.</summary>
public enum SignInGroupsError
{
    /// <summary>The claim is absent and the connection treats absence as an error.</summary>
    Missing,
    /// <summary>A value is not a string, is empty or too long, or there are too many values.</summary>
    Malformed,
    /// <summary>The provider left the groups out of the token because there are too many (Entra's <c>_claim_names</c> or <c>hasgroups</c>).</summary>
    Overage
}

public sealed class SignInAdmissionCondition
{
    public string Claim { get; set; } = "";
    public SignInConditionKind Kind { get; set; }
    public string Value { get; set; } = "";
}

/// <summary>
/// One configuration of a sign-in connection. Everything except the client secret reference is immutable; rotating the secret replaces the
/// reference on the revisions of the same client. A workspace connection's secret is in <c>secrets.sign_in_envelopes</c>
/// (<see cref="SecretId"/>), a managed connection's in <c>secrets.installation_envelopes</c> (<see cref="InstallationSecretId"/>).
/// </summary>
public sealed class SignInConnectionRevision
{
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public long Revision { get; set; }
    public string Issuer { get; set; } = "";
    public string ClientId { get; set; } = "";
    public Guid? SecretId { get; set; }
    public Guid? InstallationSecretId { get; set; }
    public string[] Scopes { get; set; } = ["openid", "profile", "email"];
    public SignInTemplate Template { get; set; }
    public SignInSubjectMapping SubjectMapping { get; set; }
    public string? EmailClaim { get; set; } = "email";
    public string? DisplayNameClaim { get; set; } = "name";
    public List<SignInAdmissionCondition> AdmissionConditions { get; set; } = [];
    /// <summary>The claim listing the person's groups; null when the connection synchronizes no groups.</summary>
    public string? GroupsClaim { get; set; }
    /// <summary>Set exactly when <see cref="GroupsClaim"/> is.</summary>
    public SignInGroupsAbsence? GroupsClaimAbsent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A connection in the workspace's allowed set; at most one is preferred.</summary>
public sealed class TenantSignInConnection
{
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public bool Preferred { get; set; }
}

public sealed class AuthenticationSession
{
    public long Revision { get; set; } = 1;
    public Guid SessionId { get; set; }
    public Guid ActorId { get; set; }
    public Guid ConnectionId { get; set; }
    /// <summary>The connection's identity revision at sign-in; the session is admitted only while it is current.</summary>
    public long IdentityRevision { get; set; }
    /// <summary>The workspace whose host the session was created on; the session is admitted only there.</summary>
    public Guid TenantId { get; set; }
    public long ActorSecurityRevision { get; set; }
    /// <summary>
    /// The workspace membership's credential revision at sign-in, or the one workspace admission recorded; null while the actor has no
    /// membership in the workspace. The session is admitted only while it equals the membership's.
    /// </summary>
    public long? CredentialRevision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    // Verified upstream authentication evidence, present only when the provider supplied it.
    public DateTimeOffset? UpstreamAuthenticatedAt { get; set; }
    public string? UpstreamAcr { get; set; }
    public string[] UpstreamAmr { get; set; } = [];
    /// <summary>The claims the connection's admission conditions named at sign-in, which workspace admission evaluates.</summary>
    public List<SessionAdmissionClaim> AdmissionClaims { get; set; } = [];
    /// <summary>
    /// The groups-claim values of the sign-in that a claims group of the connection lists, which workspace admission reconciles; null when the
    /// connection had no groups claim.
    /// </summary>
    public string[]? GroupClaimValues { get; set; }
}

/// <summary>
/// A claim an admission condition names, as the ID token carried it: how many values it had and those equal to a condition value. Only
/// matching values are kept, so the record stays within the conditions' bounds.
/// </summary>
[ComplexType]
public sealed class SessionAdmissionClaim
{
    public string Claim { get; set; } = "";
    public int Count { get; set; }
    public string[] Values { get; set; } = [];
}

public sealed class TenantActorGrant
{
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public TenantRole Role { get; set; }
}
public sealed class TenantGroupGrant
{
    public Guid TenantId { get; set; }
    public Guid GroupId { get; set; }
    public TenantRole Role { get; set; }
}
