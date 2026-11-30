using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of workspace sign-in connection administration. Connection and access revisions are decimal strings. Client secrets
// are accepted, never returned.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserSignInTemplate>))]
/// <summary><see cref="Bundled"/> is the account service an installation deploys with the platform; see <see cref="Corfedo.Contracts.Access.BundledAccountService"/>.</summary>
public enum BrowserSignInTemplate { Generic, EntraId, Okta, GoogleWorkspace, Bundled, Authentik }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSignInState>))]
public enum BrowserSignInState { Draft, Tested, Enabled, Disabled }
/// <summary>The identity key: <c>sub</c>, or Entra ID's object ID scoped by tenant (Entra ID template only).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSubjectMapping>))]
public enum BrowserSubjectMapping { Subject, EntraObjectId }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSignInConditionKind>))]
public enum BrowserSignInConditionKind { Equals, Contains }
/// <summary>What an ID token without the groups claim means: no groups, or a failed sign-in.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserGroupsAbsence>))]
public enum BrowserGroupsAbsence { NoGroups, Error }
/// <summary>Why a groups claim could not be read: missing where absence is an error, malformed, or left out for too many groups.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserGroupsError>))]
public enum BrowserGroupsError { Missing, Malformed, Overage }

/// <summary>An admission condition: the claim equals the value, or the array claim contains it.</summary>
public sealed record BrowserSignInCondition
{
    public required string Claim { get; init; }
    public required BrowserSignInConditionKind Kind { get; init; }
    public required string Value { get; init; }
}
public sealed record BrowserSignInConfiguration
{
    public required string Issuer { get; init; }
    public required string ClientId { get; init; }
    public required IReadOnlyList<string> Scopes { get; init; }
    public required BrowserSignInTemplate Template { get; init; }
    public required BrowserSubjectMapping SubjectMapping { get; init; }
    public string? EmailClaim { get; init; }
    public string? DisplayNameClaim { get; init; }
    public IReadOnlyList<BrowserSignInCondition> Conditions { get; init; } = [];
    /// <summary>The claim listing the person's groups; null when the connection synchronizes no groups.</summary>
    public string? GroupsClaim { get; init; }
    /// <summary>Set exactly when <see cref="GroupsClaim"/> is.</summary>
    public BrowserGroupsAbsence? GroupsClaimAbsent { get; init; }
}
public sealed record BrowserSignInRevision
{
    public required string Revision { get; init; }
    public required BrowserSignInConfiguration Configuration { get; init; }
}
/// <summary>The last test sign-in of a candidate revision.</summary>
public sealed record BrowserSignInTest
{
    public required string Revision { get; init; }
    public required DateTimeOffset TestedAt { get; init; }
    public required Guid TesterActorId { get; init; }
    public required string Subject { get; init; }
    public string? Email { get; init; }
    public string? DisplayName { get; init; }
    public Guid? ActorId { get; init; }
    public required bool ResolvedToTester { get; init; }
    public required bool Admitted { get; init; }
    public required bool KeepsAdministrator { get; init; }
    /// <summary>The claims groups of this connection the identity would join; null when the candidate has no groups claim.</summary>
    public IReadOnlyList<BrowserSignInTestGroup>? Groups { get; init; }
    /// <summary>Groups-claim values no group of this connection lists, at most 20.</summary>
    public required IReadOnlyList<string> UnmappedGroupValues { get; init; }
    public BrowserGroupsError? GroupsError { get; init; }
}
public sealed record BrowserSignInTestGroup
{
    public required Guid GroupId { get; init; }
    public required string Name { get; init; }
}
public sealed record BrowserSignInConnectionSummary
{
    public required Guid ConnectionId { get; init; }
    public required string Name { get; init; }
    public required BrowserSignInState State { get; init; }
    /// <summary>Managed by deployment configuration; read-only here.</summary>
    public required bool Managed { get; init; }
    public required bool Allowed { get; init; }
    public required bool Preferred { get; init; }
    public required BrowserSignInTemplate Template { get; init; }
    public required string Issuer { get; init; }
    public required bool HasCandidate { get; init; }
    public required string Revision { get; init; }
    /// <summary>Whether the working or candidate configuration names a groups claim, so claims groups can use the connection.</summary>
    public required bool ReadsGroups { get; init; }
}
public sealed record BrowserSignInConnections
{
    public required IReadOnlyList<BrowserSignInConnectionSummary> Connections { get; init; }
    public required string AccessRevision { get; init; }
}
/// <summary>
/// One connection with its working and candidate configurations and its last test. The callback URL is the redirect URI to register at the
/// provider; it contains the workspace host, so a workspace address change requires registering it again.
/// </summary>
public sealed record BrowserSignInConnection
{
    public required BrowserSignInConnectionSummary Connection { get; init; }
    public BrowserSignInRevision? Working { get; init; }
    public BrowserSignInRevision? Candidate { get; init; }
    public BrowserSignInTest? LastTest { get; init; }
    public required bool IdentityMigration { get; init; }
    public required int MembersOnlyThroughConnection { get; init; }
    public required int ClientConnectionCount { get; init; }
    public required string CallbackUrl { get; init; }
}
public sealed record BrowserSignInConnectionCreate
{
    public required string Name { get; init; }
    public required BrowserSignInConfiguration Configuration { get; init; }
    public required string ClientSecret { get; init; }
}
/// <summary>Renames the connection and writes a candidate; without a client secret the candidate keeps the current one.</summary>
public sealed record BrowserSignInConnectionChange
{
    public required string ExpectedRevision { get; init; }
    public required string Name { get; init; }
    public required BrowserSignInConfiguration Configuration { get; init; }
    public string? ClientSecret { get; init; }
}
public sealed record BrowserSignInSecretRotation
{
    public required string ExpectedRevision { get; init; }
    public required string ClientSecret { get; init; }
}
/// <summary>Activates or disables a connection at the expected revision.</summary>
public sealed record BrowserSignInConnectionTransition
{
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserSignInConnectionChanged
{
    public required Guid ConnectionId { get; init; }
    public required string Revision { get; init; }
    public required BrowserSignInState State { get; init; }
}
public sealed record BrowserAllowedSignInConnections
{
    public required IReadOnlyList<Guid> Allowed { get; init; }
    public Guid? Preferred { get; init; }
    public required string ExpectedAccessRevision { get; init; }
}
public sealed record BrowserAllowedSignInConnectionsChanged
{
    public required string AccessRevision { get; init; }
}
