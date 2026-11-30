using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of a sign-in connection's SCIM directory. Directory and access revisions are decimal strings. A credential's token is
// returned once, when it is created.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserScimState>))]
public enum BrowserScimState { Draft, Syncing, Required, Detached }

/// <summary>How the directory's group matches an offered group: by the Entra ID group object ID it sends as externalId, or by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserScimHandoverMatch>))]
public enum BrowserScimHandoverMatch { ObjectId, Name }

/// <summary>Why Corfedo refused a directory's change.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserScimProblemCause>))]
public enum BrowserScimProblemCause
{
    Malformed, TooLarge, InvalidValue, IdentityKeyMissing, IdentityKeyChanged, UserNameTaken, ExternalIdTaken, ServiceAccount, ProvisionedElsewhere, NotFound,
    UnknownMember, ObjectIdMismatch, GroupNameTaken
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserScimResourceKind>))]
public enum BrowserScimResourceKind { User = 1, Group = 2 }

/// <summary>A group offered to the directory, which its first write to the group takes over.</summary>
public sealed record BrowserScimHandover
{
    public required Guid GroupId { get; init; }
    public required string GroupName { get; init; }
    public required BrowserScimHandoverMatch Match { get; init; }
    public string? ExternalId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}
public sealed record BrowserScimHandoverCreate
{
    public required Guid GroupId { get; init; }
}
public sealed record BrowserScimHandoverWithdrawn
{
    public required Guid DirectoryId { get; init; }
    public required Guid GroupId { get; init; }
}

public sealed record BrowserScimCredential
{
    public required Guid CredentialId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public DateTimeOffset? RevokedAt { get; init; }
    public DateTimeOffset? LastUsedAt { get; init; }
}
/// <summary>
/// A problem with the directory's changes that no later success has resolved: its cause, the user or group (by name, or by id when the name is unknown), how
/// often and when, and the last failed request. Method <c>APPLY</c> is the application of a staged user once the directory syncs.
/// </summary>
public sealed record BrowserScimProblem
{
    public required BrowserScimProblemCause Cause { get; init; }
    public required BrowserScimResourceKind ResourceKind { get; init; }
    public Guid? ResourceId { get; init; }
    public string? SubjectName { get; init; }
    public required long Count { get; init; }
    public required DateTimeOffset FirstAt { get; init; }
    public required DateTimeOffset LastAt { get; init; }
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required int Status { get; init; }
    public string? ScimType { get; init; }
    public required string Detail { get; init; }
}
/// <summary>The latest proof sign-in and whether its identity key matched a provisioned directory user.</summary>
public sealed record BrowserScimProofAttempt
{
    public required DateTimeOffset At { get; init; }
    public required Guid ByActorId { get; init; }
    public required string Subject { get; init; }
    public required bool Matched { get; init; }
}
/// <summary>
/// A connection's live directory. The URL is the SCIM base address to enter at the identity provider; it contains the workspace host.
/// Counts are what the provider has pushed so far.
/// </summary>
public sealed record BrowserScimDirectory
{
    public required Guid DirectoryId { get; init; }
    public required BrowserSignInTemplate Preset { get; init; }
    public required BrowserScimState State { get; init; }
    public required string Revision { get; init; }
    public required string Url { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ProvenAt { get; init; }
    public Guid? ProvenByActorId { get; init; }
    /// <summary>Whether the proof holds for the connection's current identity configuration.</summary>
    public required bool ProofCurrent { get; init; }
    public BrowserScimProofAttempt? LastProof { get; init; }
    public required IReadOnlyList<BrowserScimCredential> Credentials { get; init; }
    public required int Users { get; init; }
    public required int StagedUsers { get; init; }
    public required int InactiveUsers { get; init; }
    public required int ManagedMembers { get; init; }
    public required int UnprovisionedMembers { get; init; }
    public DateTimeOffset? LastRequestAt { get; init; }
    /// <summary>The problems no later success has resolved, most recently seen first.</summary>
    public required IReadOnlyList<BrowserScimProblem> Problems { get; init; }
    public required bool ManagesEveryAdministrator { get; init; }
    public required IReadOnlyList<BrowserScimHandover> Handovers { get; init; }
}
public sealed record BrowserScimProvisioning
{
    public BrowserScimDirectory? Directory { get; init; }
}
public sealed record BrowserScimDirectoryChanged
{
    public required Guid DirectoryId { get; init; }
    public required string Revision { get; init; }
    public required BrowserScimState State { get; init; }
}
/// <summary>Creates a credential; with a working one, <see cref="PreviousExpiresInDays"/> (0 to 30) sets when it stops working.</summary>
public sealed record BrowserScimCredentialCreate
{
    public int? PreviousExpiresInDays { get; init; }
}
/// <summary>The new credential's bearer token, shown once.</summary>
public sealed record BrowserScimCredentialCreated
{
    public required Guid CredentialId { get; init; }
    public required string Token { get; init; }
}
/// <summary>Sets the directory's state. Requiring provisioning confirms the members it keeps out at the access revision they were listed at.</summary>
public sealed record BrowserScimStateChange
{
    public required string ExpectedRevision { get; init; }
    public required BrowserScimState State { get; init; }
    public string? ExpectedAccessRevision { get; init; }
}
/// <summary>A member a change of the directory lists for its confirmation.</summary>
public sealed record BrowserScimListedMember
{
    public required Guid ActorId { get; init; }
    public string? DisplayName { get; init; }
    public required bool Administrator { get; init; }
}
/// <summary>The covered members without a directory user, whom Required keeps out until the directory provisions them.</summary>
public sealed record BrowserScimCoverage
{
    public required Guid DirectoryId { get; init; }
    public required string AccessRevision { get; init; }
    public required IReadOnlyList<BrowserScimListedMember> Members { get; init; }
}
public sealed record BrowserScimStateChanged
{
    public required Guid DirectoryId { get; init; }
    public required string Revision { get; init; }
    public required BrowserScimState State { get; init; }
    public required string AccessRevision { get; init; }
}
/// <summary>
/// What detaching the directory changes, listed at <see cref="AccessRevision"/>: members the directory deactivated become suspended in
/// Corfedo, members Required keeps out regain access, members the directory deleted stay removed and become suspended, and its groups become
/// manual.
/// </summary>
public sealed record BrowserScimDetachment
{
    public required Guid DirectoryId { get; init; }
    public required string AccessRevision { get; init; }
    /// <summary>The members the directory manages, which Corfedo administrators manage afterwards.</summary>
    public required int ManagedMembers { get; init; }
    public required IReadOnlyList<BrowserScimListedMember> Suspended { get; init; }
    public required IReadOnlyList<BrowserScimListedMember> Restored { get; init; }
    public required IReadOnlyList<BrowserScimListedMember> Removed { get; init; }
    public required IReadOnlyList<BrowserScimDetachedGroup> Groups { get; init; }
}
public sealed record BrowserScimDetachedGroup
{
    public required Guid GroupId { get; init; }
    public required string Name { get; init; }
}
/// <summary>Detaches the directory at its revision, confirming the lists read at the access revision.</summary>
public sealed record BrowserScimDetach
{
    public required string ExpectedRevision { get; init; }
    public required string ExpectedAccessRevision { get; init; }
}
public sealed record BrowserScimDetached
{
    public required Guid DirectoryId { get; init; }
    public required string Revision { get; init; }
    public required string AccessRevision { get; init; }
}
