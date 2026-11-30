namespace Corfedo.Data.Entities.Identity;

/// <summary>
/// The lifecycle of a SCIM directory. A draft stages users without affecting memberships; a syncing directory manages memberships and
/// groups; a required one also denies covered members without a live directory user; a detached one is kept for audit and refuses requests.
/// </summary>
public enum ScimDirectoryState { Draft = 0, Syncing = 1, Required = 2, Detached = 3 }

/// <summary>
/// A SCIM directory of one workspace, linked to one sign-in connection. Its population, the connection's issuer and subject mapping when
/// the directory was created, is the set of identities its users can describe. The proof records the test sign-in that showed a
/// provisioned person's directory user resolves to the identity that person signs in with.
/// </summary>
public sealed class ScimDirectory
{
    public Guid TenantId { get; set; }
    public Guid DirectoryId { get; set; }
    public Guid ConnectionId { get; set; }
    /// <summary>The provider preset: the connection's sign-in template, which fixes the SCIM attribute that yields the subject.</summary>
    public SignInTemplate Preset { get; set; }
    public ScimDirectoryState State { get; set; }
    public string Issuer { get; set; } = "";
    public SignInSubjectMapping SubjectMapping { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid CreatedByActorId { get; set; }
    /// <summary>When a test sign-in proved the identity mapping; null before the proof and after a connection identity change voided it.</summary>
    public DateTimeOffset? ProvenAt { get; set; }
    public Guid? ProvenByActorId { get; set; }
    /// <summary>The connection identity revision the proof was made at.</summary>
    public long? ProvenIdentityRevision { get; set; }
    /// <summary>The directory user the proof matched.</summary>
    public Guid? ProvenUserId { get; set; }
    /// <summary>The latest proof sign-in, matched or not, which tells why a proof did not hold.</summary>
    public DateTimeOffset? ProofAttemptAt { get; set; }
    public Guid? ProofAttemptByActorId { get; set; }
    /// <summary>The identity key the latest proof sign-in resolved to.</summary>
    public string? ProofAttemptSubject { get; set; }
    /// <summary>Whether the latest proof sign-in's identity key equalled a live directory user's.</summary>
    public bool? ProofAttemptMatched { get; set; }
    public DateTimeOffset? DetachedAt { get; set; }
    public long Revision { get; set; } = 1;
}

/// <summary>
/// A SCIM User of a directory. <see cref="Subject"/> is the identity key the preset derives from the user; it and the actor never change.
/// A staged user (in a draft directory) has no actor. A deleted user is a tombstone: requests, filters and lists no longer see it. Detaching
/// the directory ends its live users the same way, at <see cref="ScimDirectory.DetachedAt"/>, so another directory can provision the person.
/// </summary>
public sealed class ScimDirectoryUser
{
    public Guid TenantId { get; set; }
    public Guid DirectoryId { get; set; }
    /// <summary>The SCIM <c>id</c>.</summary>
    public Guid UserId { get; set; }
    public string UserName { get; set; } = "";
    /// <summary>
    /// <see cref="UserName"/> lowered with the invariant culture: <c>userName</c> lookups and uniqueness compare it, so both use one
    /// case mapping.
    /// </summary>
    public string UserNameKey { get; set; } = "";
    public string? ExternalId { get; set; }
    public string Subject { get; set; } = "";
    /// <summary>The actor the subject's identity belongs to; null while the user is staged.</summary>
    public Guid? ActorId { get; set; }
    public bool Active { get; set; } = true;
    public string? DisplayName { get; set; }
    public string? GivenName { get; set; }
    public string? FamilyName { get; set; }
    public string? FormattedName { get; set; }
    public List<ScimEmail> Emails { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public long Revision { get; set; } = 1;
    /// <summary>
    /// The revision at which the application job last found the staged user unappliable; the job passes it over until the user changes or
    /// the person's live directory user elsewhere in the workspace ends.
    /// </summary>
    public long? RefusedRevision { get; set; }
}

public sealed class ScimEmail
{
    public string Value { get; set; } = "";
    public string? Type { get; set; }
    public bool Primary { get; set; }
}

/// <summary>A bearer credential of a directory: the SHA-256 hash of 32 random bytes shown once. Rotation gives the previous one an expiry.</summary>
public sealed class ScimDirectoryCredential
{
    public Guid TenantId { get; set; }
    public Guid DirectoryId { get; set; }
    public Guid CredentialId { get; set; }
    public byte[] Hash { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public Guid CreatedByActorId { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

/// <summary>How a pending handover matched a group to the IdP's group.</summary>
public enum ScimHandoverMatch { ObjectId = 0, Name = 1 }

/// <summary>
/// A one-time permission for a directory to take over an existing manual or claims group in place. A name match is found by the directory's
/// <c>displayName</c> lookups; an object-ID match only by its <c>externalId</c>, which the directory must send. The directory's first write to the
/// group (a create with its name or object ID, a replace or a patch) takes it over and consumes the handover.
/// </summary>
public sealed class ScimGroupHandover
{
    public Guid TenantId { get; set; }
    public Guid DirectoryId { get; set; }
    public Guid GroupId { get; set; }
    public ScimHandoverMatch Match { get; set; }
    /// <summary>The Entra ID group object ID (lowercase, hyphenated) an object-ID match expects as the SCIM <c>externalId</c>.</summary>
    public string? ExternalId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid CreatedByActorId { get; set; }
}

/// <summary>Why Corfedo refused a directory's change: the rule the request or the directory's state broke.</summary>
public enum ScimProblemCause
{
    /// <summary>The request is not valid SCIM: malformed JSON, an unsupported filter or path, or a value of the wrong type.</summary>
    Malformed = 0,
    /// <summary>The request body is larger than the endpoint reads.</summary>
    TooLarge = 1,
    /// <summary>A value Corfedo cannot store, such as a missing userName or displayName.</summary>
    InvalidValue = 2,
    /// <summary>The user carries no value for the preset's identity key.</summary>
    IdentityKeyMissing = 3,
    /// <summary>A change would move the user's identity key to another person.</summary>
    IdentityKeyChanged = 4,
    UserNameTaken = 5,
    ExternalIdTaken = 6,
    /// <summary>The identity belongs to a service account, which a directory cannot provision.</summary>
    ServiceAccount = 7,
    /// <summary>The person already has a live directory user in another directory of the workspace.</summary>
    ProvisionedElsewhere = 8,
    /// <summary>A change names a user or group the directory does not have.</summary>
    NotFound = 9,
    /// <summary>A group member is not a live user of the directory.</summary>
    UnknownMember = 10,
    /// <summary>A write to a group offered by Entra ID object ID carries another object ID.</summary>
    ObjectIdMismatch = 11,
    GroupNameTaken = 12
}

public enum ScimResourceKind { User = 1, Group = 2 }

/// <summary>
/// A refused change of a directory that no later success has resolved: one row per cause and user or group, with how often and when it happened
/// and the last failed request. A later successful write to the same user or group, or a create under the same name, deletes it; a fix in
/// the provider that sends no such request leaves the row until newer problems displace it. A directory keeps its most recently seen ones,
/// and detaching deletes them.
/// </summary>
public sealed class ScimRequestProblem
{
    public Guid TenantId { get; set; }
    public Guid DirectoryId { get; set; }
    public Guid ProblemId { get; set; }
    public ScimProblemCause Cause { get; set; }
    public ScimResourceKind ResourceKind { get; set; }
    /// <summary>The user or group the change named by its SCIM <c>id</c>; null for a create or an id that is not one.</summary>
    public Guid? ResourceId { get; set; }
    /// <summary>
    /// What identifies the user or group among the directory's problems of a cause: its <see cref="ResourceId"/>, otherwise the comparison
    /// key of its name, otherwise empty.
    /// </summary>
    public string SubjectKey { get; set; } = "";
    /// <summary>The user's userName or the group's displayName, as the request or the stored resource names it.</summary>
    public string? SubjectName { get; set; }
    public long Count { get; set; }
    public DateTimeOffset FirstAt { get; set; }
    public DateTimeOffset LastAt { get; set; }
    /// <summary>The last failed request: its method (<c>APPLY</c> for the application job), path, status, <c>scimType</c> and detail.</summary>
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public int Status { get; set; }
    public string? ScimType { get; set; }
    public string Detail { get; set; } = "";
}
