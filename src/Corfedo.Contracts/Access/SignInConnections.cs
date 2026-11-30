using System.Text;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Access;

/// <summary>A provider template: it fills the mapping defaults and decides which fields the settings page shows.</summary>
public enum AccessSignInTemplate { Generic = 0, EntraId = 1, Okta = 2, GoogleWorkspace = 3, Bundled = 4, Authentik = 5 }

/// <summary>
/// Draft → Tested → Enabled → Disabled. Editing an enabled connection creates a candidate while the working revision stays usable. Removed
/// connections are not listed.
/// </summary>
public enum AccessSignInState { Draft = 0, Tested = 1, Enabled = 2, Disabled = 3 }

/// <summary>The identity key: <c>sub</c>, or Entra ID's <c>oid</c> scoped by <c>tid</c> (Entra ID template only).</summary>
public enum AccessSubjectMapping { Subject = 0, EntraObjectId = 1 }

public enum AccessConditionKind { Equals = 0, Contains = 1 }

/// <summary>What an ID token without the groups claim means: no groups (Keycloak omits the claim for a user without groups) or a failed sign-in.</summary>
public enum AccessGroupsAbsence { NoGroups = 0, Error = 1 }

/// <summary>Why a groups claim could not be read: absent where absence is an error, malformed, or left out by the provider for too many groups.</summary>
public enum AccessGroupsError { Missing = 0, Malformed = 1, Overage = 2 }

public static class SignInRules
{
    public const int MaximumNameLength = 100;
    public const int MaximumConditions = 16;
    public const int MaximumConditionValueBytes = 1024;
    public const int MaximumSecretBytes = 4096;
    /// <summary>The most groups-claim values a sign-in reads; a token with more is malformed.</summary>
    public const int MaximumGroupValues = 1000;
    public const int MaximumGroupValueBytes = 1024;
    /// <summary>The most unmapped groups-claim values a test sign-in records.</summary>
    public const int MaximumUnmappedGroupValues = 20;

    public static void Connection(Guid connectionId)
    {
        if (connectionId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A sign-in connection is required.");
    }

    public static void Revision(long revision)
    {
        if (revision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive revision is required.");
    }

    public static void Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameLength || name != name.Trim() || name.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument, $"A connection name has 1–{MaximumNameLength} characters without surrounding spaces or control characters.");
    }

    public static void Secret(string secret)
    {
        if (string.IsNullOrEmpty(secret) || Encoding.UTF8.GetByteCount(secret) > MaximumSecretBytes || secret.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument, $"A client secret has 1–{MaximumSecretBytes} bytes without control characters.");
    }

    public static void Configuration(SignInConfigurationInput configuration)
    {
        if (configuration is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "A sign-in configuration is required.");
        if (!Uri.TryCreate(configuration.Issuer, UriKind.Absolute, out var issuer) || issuer.Scheme is not ("https" or "http")
            || issuer.UserInfo.Length != 0 || issuer.Query.Length != 0 || issuer.Fragment.Length != 0 || Encoding.UTF8.GetByteCount(configuration.Issuer) > 512)
            throw new OperationFailure(FailureCode.InvalidArgument, "The issuer is an absolute URL of at most 512 bytes without credentials, query or fragment.");
        if (string.IsNullOrWhiteSpace(configuration.ClientId) || Encoding.UTF8.GetByteCount(configuration.ClientId) > 256 || configuration.ClientId.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument, "A client ID has 1–256 bytes without control characters.");
        if (configuration.Scopes is null || !configuration.Scopes.Contains("openid", StringComparer.Ordinal) || configuration.Scopes.Count > 32
            || configuration.Scopes.Any(x => string.IsNullOrEmpty(x) || x.Length > 128 || x.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            || configuration.Scopes.Distinct(StringComparer.Ordinal).Count() != configuration.Scopes.Count)
            throw new OperationFailure(FailureCode.InvalidArgument, "Scopes are at most 32 distinct values of 1–128 characters including openid.");
        if (!Enum.IsDefined(configuration.Template) || !Enum.IsDefined(configuration.SubjectMapping))
            throw new OperationFailure(FailureCode.InvalidArgument, "Unknown template or subject mapping.");
        // A workspace administrator could otherwise key identities by a value another workspace trusts on the same issuer.
        if (configuration.SubjectMapping == AccessSubjectMapping.EntraObjectId && configuration.Template != AccessSignInTemplate.EntraId)
            throw new OperationFailure(FailureCode.InvalidArgument, "Only the Entra ID template keys identities by object ID. Other providers use sub.");
        Claim(configuration.EmailClaim, optional: true);
        Claim(configuration.DisplayNameClaim, optional: true);
        Claim(configuration.GroupsClaim, optional: true);
        if ((configuration.GroupsClaim is null) != (configuration.GroupsClaimAbsent is null)
            || (configuration.GroupsClaimAbsent is { } absence && !Enum.IsDefined(absence)))
            throw new OperationFailure(FailureCode.InvalidArgument, "A groups claim names what its absence means, and only a groups claim does.");
        if (configuration.Conditions is null || configuration.Conditions.Count > MaximumConditions)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A connection has at most {MaximumConditions} admission conditions.");
        foreach (var condition in configuration.Conditions)
        {
            if (condition is null || !Enum.IsDefined(condition.Kind) || string.IsNullOrEmpty(condition.Value)
                || Encoding.UTF8.GetByteCount(condition.Value) > MaximumConditionValueBytes || condition.Value.Any(char.IsControl))
                throw new OperationFailure(FailureCode.InvalidArgument, $"An admission condition compares a claim with a value of 1–{MaximumConditionValueBytes} bytes.");
            Claim(condition.Claim, optional: false);
        }
    }

    /// <summary>Groups-claim values as a sign-in read them: bounded and distinct.</summary>
    public static void GroupValues(IReadOnlyList<string>? values)
    {
        if (values is not null
            && (values.Count > MaximumGroupValues
                || values.Any(x => string.IsNullOrEmpty(x) || Encoding.UTF8.GetByteCount(x) > MaximumGroupValueBytes)
                || values.Distinct(StringComparer.Ordinal).Count() != values.Count))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A sign-in records at most {MaximumGroupValues} distinct groups-claim values of 1–{MaximumGroupValueBytes} bytes.");
    }

    private static void Claim(string? claim, bool optional)
    {
        if (claim is null && optional) return;
        if (string.IsNullOrEmpty(claim) || claim.Length > 100 || claim.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new OperationFailure(FailureCode.InvalidArgument, "A claim name has 1–100 characters without spaces or control characters.");
    }
}

[MessagePackObject]
public sealed record SignInCondition
{
    [Key(0)] public required string Claim { get; init; }
    [Key(1)] public required AccessConditionKind Kind { get; init; }
    [Key(2)] public required string Value { get; init; }
}

/// <summary>
/// The issuer, client and claim mapping of a connection revision. Email and display name are profile data; admission conditions decide
/// which signed-in people the workspace admits; the groups claim places them in the connection's claims groups at each sign-in.
/// </summary>
[MessagePackObject]
public sealed record SignInConfigurationInput
{
    [Key(0)] public required string Issuer { get; init; }
    [Key(1)] public required string ClientId { get; init; }
    [Key(2)] public IReadOnlyList<string> Scopes { get; init; } = ["openid", "profile", "email"];
    [Key(3)] public required AccessSignInTemplate Template { get; init; }
    [Key(4)] public required AccessSubjectMapping SubjectMapping { get; init; }
    [Key(5)] public string? EmailClaim { get; init; } = "email";
    [Key(6)] public string? DisplayNameClaim { get; init; } = "name";
    [Key(7)] public IReadOnlyList<SignInCondition> Conditions { get; init; } = [];
    /// <summary>The claim listing the person's groups; null when the connection synchronizes no groups.</summary>
    [Key(8)] public string? GroupsClaim { get; init; }
    /// <summary>Set exactly when <see cref="GroupsClaim"/> is.</summary>
    [Key(9)] public AccessGroupsAbsence? GroupsClaimAbsent { get; init; }
}

[MessagePackObject]
public sealed record SignInConfiguration
{
    [Key(0)] public required long Revision { get; init; }
    [Key(1)] public required SignInConfigurationInput Settings { get; init; }
}

/// <summary>The last test sign-in of a candidate revision.</summary>
[MessagePackObject]
public sealed record SignInTest
{
    [Key(0)] public required long Revision { get; init; }
    [Key(1)] public required DateTimeOffset TestedAt { get; init; }
    [Key(2)] public required Guid TesterActorId { get; init; }
    [Key(3)] public required string Subject { get; init; }
    [Key(4)] public string? Email { get; init; }
    [Key(5)] public string? DisplayName { get; init; }
    /// <summary>The actor the identity belongs to, when it already exists.</summary>
    [Key(6)] public Guid? ActorId { get; init; }
    /// <summary>Whether the tester signed in as their own existing identity.</summary>
    [Key(7)] public required bool ResolvedToTester { get; init; }
    [Key(8)] public required bool Admitted { get; init; }
    [Key(9)] public required bool KeepsAdministrator { get; init; }
    /// <summary>The live claims groups of this connection the identity would join; null when the candidate has no groups claim.</summary>
    [Key(10)] public IReadOnlyList<SignInTestGroup>? Groups { get; init; }
    /// <summary>Groups-claim values no group of this connection lists, at most <see cref="SignInRules.MaximumUnmappedGroupValues"/>.</summary>
    [Key(11)] public IReadOnlyList<string> UnmappedGroupValues { get; init; } = [];
    /// <summary>Why the groups claim could not be read; a sign-in with this result fails.</summary>
    [Key(12)] public AccessGroupsError? GroupsError { get; init; }
}

[MessagePackObject]
public sealed record SignInTestGroup
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required string Name { get; init; }
}

[MessagePackObject]
public sealed record SignInConnectionSummary
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
    /// <summary>Managed by deployment configuration; read-only here.</summary>
    [Key(3)] public required bool Managed { get; init; }
    [Key(4)] public required bool Allowed { get; init; }
    [Key(5)] public required bool Preferred { get; init; }
    /// <summary>The template and issuer of the working revision, or of the candidate when there is none.</summary>
    [Key(6)] public required AccessSignInTemplate Template { get; init; }
    [Key(7)] public required string Issuer { get; init; }
    [Key(8)] public required bool HasCandidate { get; init; }
    [Key(9)] public required long Revision { get; init; }
    /// <summary>Whether the working or candidate revision names a groups claim, so claims groups can use the connection.</summary>
    [Key(10)] public required bool ReadsGroups { get; init; }
}

/// <summary>The workspace's sign-in connections and the access revision that guards its allowed set.</summary>
[Operation("access.sign_in.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInRead)]
[MessagePackObject]
public sealed record ListSignInConnectionsRequest : IOperation<ListSignInConnectionsResponse>;

[MessagePackObject]
public sealed record ListSignInConnectionsResponse
{
    [Key(0)] public required IReadOnlyList<SignInConnectionSummary> Connections { get; init; }
    [Key(1)] public required long AccessRevision { get; init; }
}

/// <summary>
/// One connection with its working and candidate configurations (never the secret) and its last test. For an identity migration
/// (a candidate that changes the issuer, client ID or subject mapping) the counts show who relies on the working configuration.
/// </summary>
[Operation("access.sign_in.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInRead)]
[MessagePackObject]
public sealed record GetSignInConnectionRequest : IOperation<GetSignInConnectionResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    public void Validate() => SignInRules.Connection(ConnectionId);
}

[MessagePackObject]
public sealed record GetSignInConnectionResponse
{
    [Key(0)] public required SignInConnectionSummary Connection { get; init; }
    [Key(1)] public SignInConfiguration? Working { get; init; }
    [Key(2)] public SignInConfiguration? Candidate { get; init; }
    [Key(3)] public SignInTest? LastTest { get; init; }
    [Key(4)] public required bool IdentityMigration { get; init; }
    /// <summary>Members whose identities match this connection and no other enabled connection of the allowed set.</summary>
    [Key(5)] public required int MembersOnlyThroughConnection { get; init; }
    /// <summary>Active interactive client connections authenticated through this connection.</summary>
    [Key(6)] public required int ClientConnectionCount { get; init; }
}

/// <summary>Creates a draft connection; its first configuration is the candidate. Requires an administrator.</summary>
[Operation("access.sign_in.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record CreateSignInConnectionRequest : IOperation<CreateSignInConnectionResponse>
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required SignInConfigurationInput Configuration { get; init; }
    [Key(2)] public required string ClientSecret { get; init; }
    public void Validate()
    {
        SignInRules.Name(Name);
        SignInRules.Configuration(Configuration);
        SignInRules.Secret(ClientSecret);
    }
}

/// <summary>
/// Renames the connection and writes a new candidate configuration. Without a client secret the candidate keeps the secret of the
/// revision it replaces. Requires an administrator.
/// </summary>
[Operation("access.sign_in.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeSignInConnectionRequest : IOperation<ChangeSignInConnectionResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required string Name { get; init; }
    [Key(3)] public required SignInConfigurationInput Configuration { get; init; }
    [Key(4)] public string? ClientSecret { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(ExpectedRevision);
        SignInRules.Name(Name);
        SignInRules.Configuration(Configuration);
        if (ClientSecret is not null) SignInRules.Secret(ClientSecret);
    }
}

/// <summary>
/// Replaces the client secret of the working revision and of a candidate for the same issuer and client, at once. It ends no session.
/// Requires an administrator.
/// </summary>
[Operation("access.sign_in.secret.rotate", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RotateSignInSecretRequest : IOperation<RotateSignInSecretResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required string ClientSecret { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(ExpectedRevision);
        SignInRules.Secret(ClientSecret);
    }
}

/// <summary>Authorizes a test sign-in of the candidate by the caller; returns the candidate revision the test signs in through.</summary>
[Operation("access.sign_in.test.start", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite)]
[MessagePackObject]
public sealed record StartSignInTestRequest : IOperation<StartSignInTestResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    public void Validate() => SignInRules.Connection(ConnectionId);
}

[MessagePackObject]
public sealed record StartSignInTestResponse
{
    [Key(0)] public required long CandidateRevision { get; init; }
}

/// <summary>
/// Records the verified outcome of the caller's test sign-in through the candidate revision. The issuer invokes it on the Issuer channel when
/// the test sign-in completes; it creates no session or membership. A tested draft becomes <see cref="AccessSignInState.Tested"/>. With a
/// groups claim on the candidate, <see cref="GroupValues"/> are the values the token carried, or <see cref="GroupsError"/> says why they
/// could not be read.
/// </summary>
[Operation("access.sign_in.test.record", PlatformRole.Gateway)]
[Expose(PlatformRole.Issuer)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RecordSignInTestRequest : IOperation<RecordSignInTestResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long CandidateRevision { get; init; }
    [Key(2)] public required string Subject { get; init; }
    [Key(3)] public string? Email { get; init; }
    [Key(4)] public string? DisplayName { get; init; }
    [Key(5)] public required bool Admitted { get; init; }
    [Key(6)] public IReadOnlyList<string>? GroupValues { get; init; }
    [Key(7)] public AccessGroupsError? GroupsError { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(CandidateRevision);
        if (string.IsNullOrEmpty(Subject) || Encoding.UTF8.GetByteCount(Subject) > 512 || Email?.Length > 320 || DisplayName?.Length > 200)
            throw new OperationFailure(FailureCode.InvalidArgument, "A test sign-in records a bounded subject and profile.");
        SignInRules.GroupValues(GroupValues);
        if ((GroupValues is not null && GroupsError is not null) || (GroupsError is { } error && !Enum.IsDefined(error)))
            throw new OperationFailure(FailureCode.InvalidArgument, "A test sign-in records groups-claim values or why they could not be read.");
    }
}

/// <summary>
/// Makes the tested candidate the working revision, or re-enables a disabled connection without a candidate. Activating an identity
/// migration ends the connection's sessions and interactive client connections. Refused when afterwards no active administrator could
/// sign in, and when the candidate has no groups claim while the connection owns claims groups. Requires an administrator.
/// </summary>
[Operation("access.sign_in.activate", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ActivateSignInConnectionRequest : IOperation<ActivateSignInConnectionResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(ExpectedRevision);
    }
}

/// <summary>
/// Disables an enabled connection; it stops admitting sign-ins and sessions, and its claims groups keep their members unchanged. Refused when
/// no administrator could sign in afterwards.
/// </summary>
[Operation("access.sign_in.disable", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record DisableSignInConnectionRequest : IOperation<DisableSignInConnectionResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(ExpectedRevision);
    }
}

/// <summary>
/// Removes a connection that deployment configuration does not manage. It keeps the connection's name for history, deletes its configuration
/// and client secret, leaves the allowed set and stops admitting sign-ins and sessions. Removing an enabled connection is refused when no
/// administrator could sign in afterwards, and removing a connection that owns claims groups is refused. Removing a removed connection
/// changes nothing. Requires an administrator.
/// </summary>
[Operation("access.sign_in.remove", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RemoveSignInConnectionRequest : IOperation<RemoveSignInConnectionResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(ExpectedRevision);
    }
}

[MessagePackObject]
public sealed record RemoveSignInConnectionResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
}

[MessagePackObject]
public sealed record CreateSignInConnectionResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

[MessagePackObject]
public sealed record ChangeSignInConnectionResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

[MessagePackObject]
public sealed record RotateSignInSecretResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

[MessagePackObject]
public sealed record RecordSignInTestResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

[MessagePackObject]
public sealed record ActivateSignInConnectionResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

[MessagePackObject]
public sealed record DisableSignInConnectionResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

/// <summary>
/// Sets the workspace's allowed connections and its preferred one, which must be an enabled member of the set. Managed connections stay
/// allowed. Refused when afterwards no active administrator could sign in. Requires an administrator.
/// </summary>
[Operation("access.sign_in.allowed.set", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetAllowedSignInConnectionsRequest : IOperation<SetAllowedSignInConnectionsResponse>
{
    public const int MaximumConnections = 20;
    [Key(0)] public required IReadOnlyList<Guid> Allowed { get; init; }
    [Key(1)] public Guid? Preferred { get; init; }
    [Key(2)] public required long ExpectedAccessRevision { get; init; }
    public void Validate()
    {
        if (Allowed is null || Allowed.Count > MaximumConnections || Allowed.Any(x => x == Guid.Empty) || Allowed.Distinct().Count() != Allowed.Count
            || (Preferred is { } preferred && !Allowed.Contains(preferred)) || ExpectedAccessRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"Name at most {MaximumConnections} distinct connections, a preferred one among them, and a positive access revision.");
    }
}

[MessagePackObject]
public sealed record SetAllowedSignInConnectionsResponse
{
    [Key(0)] public required long AccessRevision { get; init; }
}
