using System.Text.Json;
using System.Text.Json.Serialization;

namespace Corfedo.Runtime.Audit;

/// <summary>The detail records of audited actions. Changes are <c>{ from, to }</c> pairs of the changed fields, removals carry counts and causes are enums.</summary>
public sealed record AuditChange<T>
{
    // A null end of a change is written, so every change reads as a { from, to } pair.
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public required T From { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public required T To { get; init; }
}

public static class AuditChange
{
    /// <summary>The change from one value to another; null when the values are equal.</summary>
    public static AuditChange<T>? Of<T>(T from, T to) => EqualityComparer<T>.Default.Equals(from, to) ? null : new() { From = from, To = to };
}

[JsonConverter(typeof(AuditEnumConverter<SessionRevocationCause>))]
public enum SessionRevocationCause { SignedOut, MemberRemoved, MembershipSuspended, DirectoryDeactivated, DirectoryNotProvisioned }

[JsonConverter(typeof(AuditEnumConverter<AccountUnlinkCause>))]
public enum AccountUnlinkCause { Requested, MemberRemoved, TokenRevoked, Administrator }

[JsonConverter(typeof(AuditEnumConverter<ConnectionRevocationCause>))]
public enum ConnectionRevocationCause { Requested, MemberRemoved, MembershipSuspended, ServiceAccountSuspended, Replay, Maintenance, ClientIdMismatch, DirectoryDeactivated, DirectoryNotProvisioned }

/// <summary>Why a received completion can no longer be accepted.</summary>
[JsonConverter(typeof(AuditEnumConverter<CompletionRevocationCause>))]
public enum CompletionRevocationCause { Superseded, RepositoryDeleted, TenantInactive }

[JsonConverter(typeof(AuditEnumConverter<MembershipAdmission>))]
public enum MembershipAdmission { Created, Restored }

[JsonConverter(typeof(AuditEnumConverter<ScimMembershipProvisioning>))]
public enum ScimMembershipProvisioning { Created, Restored, Adopted }

[JsonConverter(typeof(AuditEnumConverter<RecoveryAppointment>))]
public enum RecoveryAppointment { Created, Restored, Reactivated }

[JsonConverter(typeof(AuditEnumConverter<SignInConnectionChange>))]
public enum SignInConnectionChange { Configured, CandidateDiscarded, Renamed }

[JsonConverter(typeof(AuditEnumConverter<ConnectionRepositories>))]
public enum ConnectionRepositories { All, Selected }

/// <summary>How a save changed the workspace instructions for Corfedo AI.</summary>
[JsonConverter(typeof(AuditEnumConverter<InstructionsChange>))]
public enum InstructionsChange { Set, Changed, Cleared, Unchanged }

public sealed record SessionRevokedDetail { public required SessionRevocationCause Cause { get; init; } }
public sealed record ConnectionRevokedDetail { public required ConnectionRevocationCause Cause { get; init; } }
public sealed record MembershipAdmittedDetail { public required MembershipAdmission Admission { get; init; } }
public sealed record RecoveryAppointedDetail { public required RecoveryAppointment Appointment { get; init; } }

public sealed record MembershipChangedDetail
{
    public AuditChange<string>? Role { get; init; }
    public AuditChange<string>? State { get; init; }
}

public sealed record MembershipRemovedDetail
{
    public required int Groups { get; init; }
    public required int TenantRoles { get; init; }
    public required int RepositoryGrants { get; init; }
    public required int ApiKeys { get; init; }
    public required int InteractiveConnections { get; init; }
    public required int Sessions { get; init; }
}

public sealed record GroupChangedDetail
{
    public AuditChange<string>? Name { get; init; }
    /// <summary>Whether the description changed; its text is not recorded.</summary>
    public bool DescriptionChanged { get; init; }
    public IReadOnlyList<string> TenantRolesAdded { get; init; } = [];
    public IReadOnlyList<string> TenantRolesRemoved { get; init; } = [];
    /// <summary>
    /// Who manages the members: <c>manual</c>, <c>sign_in_claims</c> or <c>directory</c>; the connection or the directory is a reference.
    /// </summary>
    public AuditChange<string>? Source { get; init; }
    /// <summary>Whether a claims group's claim values changed; the values are not recorded.</summary>
    public bool ClaimValuesChanged { get; init; }
    /// <summary>Members a source change to sign-in claims removed; they rejoin from sign-in.</summary>
    public int MembersCleared { get; init; }
    /// <summary>Members a directory added and removed in one request; an administrator's member changes have an entry per member.</summary>
    public int MembersAdded { get; init; }
    public int MembersRemoved { get; init; }
}

public sealed record GroupDeletedDetail
{
    public required int Members { get; init; }
    public required int TenantRoles { get; init; }
    public required int RepositoryBindings { get; init; }
}

/// <summary>The saved contexts the repository was removed from; the rest of its data is cleaned up afterwards.</summary>
public sealed record RepositoryDeletedDetail { public required int SavedContexts { get; init; } }

public sealed record RepositoryGrantDetail { public required string Role { get; init; } }

public sealed record SavedContextChangedDetail
{
    public AuditChange<string>? Name { get; init; }
    /// <summary>Whether the description changed; its text is not recorded.</summary>
    public bool DescriptionChanged { get; init; }
    public int RepositoriesAdded { get; init; }
    public int RepositoriesRemoved { get; init; }
}

public sealed record AllowedSignInChangedDetail
{
    public required int Allowed { get; init; }
    public Guid? Preferred { get; init; }
    /// <summary>The change applied the deployment's managed connections.</summary>
    public bool Managed { get; init; }
}

public sealed record SignInConnectionCreatedDetail
{
    public required string Template { get; init; }
    /// <summary>The managed connection's key when <c>connections apply</c> made the change.</summary>
    public string? ManagedKey { get; init; }
}

public sealed record SignInConnectionChangedDetail
{
    public required SignInConnectionChange Change { get; init; }
    public long? Candidate { get; init; }
    /// <summary>The working revision a managed connection's configuration change applied.</summary>
    public long? Revision { get; init; }
    public string? ManagedKey { get; init; }
}

public sealed record ScimDirectoryCreatedDetail
{
    /// <summary>The provider preset, from the linked connection's template.</summary>
    public required string Preset { get; init; }
}

/// <summary>What a detachment changed: members passed to Corfedo administrators, suspended, let in again and kept removed, and groups made manual.</summary>
public sealed record ScimDirectoryDetachedDetail
{
    public required int Managed { get; init; }
    public required int Suspended { get; init; }
    public required int Restored { get; init; }
    public required int Removed { get; init; }
    public required int Groups { get; init; }
    public required int Credentials { get; init; }
}

public sealed record ScimDirectoryProvenDetail
{
    /// <summary>The linked connection's identity revision the test sign-in proved the mapping at.</summary>
    public required long IdentityRevision { get; init; }
}

/// <summary>A directory user applied to the workspace: how its membership was provisioned and whether its identity was created for it.</summary>
public sealed record ScimUserProvisionedDetail
{
    public required ScimMembershipProvisioning Membership { get; init; }
    public required bool IdentityCreated { get; init; }
    public required bool Active { get; init; }
}

/// <summary>A change of an applied directory user: <c>active</c> when it changed, and the names of the changed profile attributes.</summary>
public sealed record ScimUserChangedDetail
{
    public AuditChange<bool>? Active { get; init; }
    public IReadOnlyList<string> Attributes { get; init; } = [];
}

/// <summary>A group offered to a directory: how the directory's group matches it, <c>object_id</c> or <c>name</c>.</summary>
public sealed record ScimHandoverDetail
{
    public required string Match { get; init; }
}

public sealed record ScimCredentialDetail
{
    public required Guid Credential { get; init; }
    /// <summary>When a credential the new one rotates out stops working.</summary>
    public DateTimeOffset? PreviousExpiresAt { get; init; }
}

public sealed record SignInConnectionRevisionDetail
{
    public long? Revision { get; init; }
    public bool IdentityMigration { get; init; }
    public bool Reenabled { get; init; }
    public string? ManagedKey { get; init; }
}

public sealed record SignInConnectionManagedDetail { public string? ManagedKey { get; init; } }

/// <summary>The state the connection had when it was removed: <c>draft</c>, <c>tested</c>, <c>enabled</c> or <c>disabled</c>.</summary>
public sealed record SignInConnectionRemovedDetail { public required string State { get; init; } }

/// <summary>The service account's workspace roles; repository access has its own <c>grant.repository.added</c> rows.</summary>
public sealed record ServiceAccountCreatedDetail { public required IReadOnlyList<string> TenantRoles { get; init; } }

/// <summary>The changed fields of a service account; repository access changes have their own <c>grant.repository.*</c> rows.</summary>
public sealed record ServiceAccountChangedDetail
{
    public AuditChange<string>? Name { get; init; }
    /// <summary>Whether the description changed; its text is not recorded.</summary>
    public bool DescriptionChanged { get; init; }
    public AuditChange<string>? State { get; init; }
    public IReadOnlyList<string> TenantRolesAdded { get; init; } = [];
    public IReadOnlyList<string> TenantRolesRemoved { get; init; } = [];
}

/// <summary>What an API key was granted when it was created. Selected repositories are counted, not listed.</summary>
public sealed record ApiKeyCreatedDetail
{
    public required IReadOnlyList<string> Scopes { get; init; }
    public required ConnectionRepositories Repositories { get; init; }
    /// <summary>The number of selected repositories; null when all are granted.</summary>
    public int? SelectedRepositories { get; init; }
    /// <summary>The key's expiry; null for a service-account key without one.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
    /// <summary>The networks the key may be used from; null when it is not restricted.</summary>
    public IReadOnlyList<string>? Networks { get; init; }
}

/// <summary>
/// The changed workspace client policy: API and MCP access, their groups, the MCP client mode and the selected MCP clients. Catalogue
/// clients are named; groups and custom clients are counted, as group names change and client ID URLs do not fit the detail.
/// </summary>
public sealed record ClientPolicyChangedDetail
{
    public AuditChange<string>? Api { get; init; }
    public AuditChange<string>? Mcp { get; init; }
    public int ApiGroupsAdded { get; init; }
    public int ApiGroupsRemoved { get; init; }
    public int McpGroupsAdded { get; init; }
    public int McpGroupsRemoved { get; init; }
    public AuditChange<string>? McpClients { get; init; }
    public IReadOnlyList<string> CatalogueClientsAdded { get; init; } = [];
    public IReadOnlyList<string> CatalogueClientsRemoved { get; init; } = [];
    public int CustomClientsAdded { get; init; }
    public int CustomClientsRemoved { get; init; }
}

/// <summary>The changed workspace API-key policy; a null lifetime is the installation's limit.</summary>
public sealed record ApiKeyPolicyChangedDetail
{
    public AuditChange<string>? PersonalApiKeys { get; init; }
    public AuditChange<int?>? PersonalMaxLifetimeDays { get; init; }
    public AuditChange<int?>? ServiceMaxLifetimeDays { get; init; }
}

public sealed record ClientDocumentDetail { public required string Hash { get; init; } }

/// <summary>
/// What an interactive connection was granted when it was authorized. Selected repositories are counted, not listed: the connection shows its
/// current selection, and the count cannot recover which repositories were selected once they or the connection are deleted. The grant is the
/// connection's ceiling; the person's own repository access and workspace policy still apply.
/// </summary>
public sealed record ConnectionAuthorizedDetail
{
    /// <summary>The workspace API or MCP resource.</summary>
    public required string Resource { get; init; }
    /// <summary>The granted scopes, <c>offline_access</c> included.</summary>
    public required IReadOnlyList<string> Scopes { get; init; }
    public required ConnectionRepositories Repositories { get; init; }
    /// <summary>The number of selected repositories; null when all are granted.</summary>
    public int? SelectedRepositories { get; init; }
    /// <summary>The connection's maximum lifetime.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }
    /// <summary>The deadline set by the age of the sign-in that authorized it.</summary>
    public required DateTimeOffset AuthenticationExpiresAt { get; init; }
    /// <summary>The inactivity deadline at authorization; use extends it.</summary>
    public required DateTimeOffset InactivityExpiresAt { get; init; }
    /// <summary>Whether a matching consent already existed; the person still chose Allow.</summary>
    public required bool ExistingConsent { get; init; }
    /// <summary>The scheme and host that receive the authorization response.</summary>
    public string? Redirect { get; init; }
}

public sealed record ClientNotAllowedDetail
{
    public required Guid Workspace { get; init; }
    public required string Resource { get; init; }
}

public sealed record ForgeConnectionCreatedDetail
{
    public required string Provider { get; init; }
    public required string Origin { get; init; }
    public required string CredentialKind { get; init; }
}

/// <summary>The changed fields of a forge connection; the credential is never recorded, only whether it was replaced.</summary>
public sealed record ForgeConnectionChangedDetail
{
    public AuditChange<string>? Name { get; init; }
    public AuditChange<bool>? Enabled { get; init; }
    public bool CredentialReplaced { get; init; }
}

/// <summary>The changed synchronization intervals in minutes; null is manual only.</summary>
public sealed record ForgeSyncChangedDetail
{
    public AuditChange<int?>? ChangeCheckMinutes { get; init; }
    public AuditChange<int?>? DiscoveryMinutes { get; init; }
}

/// <summary>A new discovery rule's settings. Patterns are counted; listed repositories are counted, not named.</summary>
public sealed record DiscoveryRuleCreatedDetail
{
    /// <summary>The forge owner the rule discovers under; null for a list rule or the whole connection.</summary>
    public string? Owner { get; init; }
    public required bool Enabled { get; init; }
    public required bool IncludeArchived { get; init; }
    public required bool IndexAutomatically { get; init; }
    public required int IncludePatterns { get; init; }
    public required int ExcludePatterns { get; init; }
    /// <summary>The number of listed repositories; null for a namespace rule.</summary>
    public int? ListSize { get; init; }
}

/// <summary>The changed fields of a discovery rule. Pattern text and repository names are not recorded.</summary>
public sealed record DiscoveryRuleChangedDetail
{
    public AuditChange<string>? Name { get; init; }
    public AuditChange<string?>? Owner { get; init; }
    public AuditChange<bool>? Enabled { get; init; }
    public AuditChange<bool>? IncludeArchived { get; init; }
    public AuditChange<bool>? IndexAutomatically { get; init; }
    public bool IncludeChanged { get; init; }
    public bool ExcludeChanged { get; init; }
    /// <summary>The number of listed repositories; null for a namespace rule.</summary>
    public AuditChange<int?>? ListSize { get; init; }
}

/// <summary>
/// The changed indexing configuration of a repository: the ref selector and the names of the changed settings (<c>exclude_overrides</c>,
/// <c>include_overrides</c>, <c>max_file_bytes</c>, <c>max_partition_bytes</c>, <c>identifier_budget_per_module</c>,
/// <c>import_budget_per_module</c>, <c>dependencies_enabled</c>, <c>include_dependency_files</c>).
/// </summary>
public sealed record RepositoryConfigurationChangedDetail
{
    public AuditChange<string>? RefSelector { get; init; }
    public required IReadOnlyList<string> Settings { get; init; }
}

public sealed record DiscoveryPageDetail { public required int Page { get; init; } }

public sealed record BuildAttemptDetail
{
    public required int Attempt { get; init; }
    /// <summary>The commit the build indexes.</summary>
    public required string Commit { get; init; }
}

/// <summary>
/// A build attempt that ended without an accepted index: the engine's failure kind for a reported failure, or the validation error code for
/// a rejected completion.
/// </summary>
public sealed record BuildFailureDetail
{
    public required int Attempt { get; init; }
    /// <summary>The commit the build indexes.</summary>
    public required string Commit { get; init; }
    public string? FailureKind { get; init; }
    public string? ErrorCode { get; init; }
}

/// <summary>The build search now serves: its commit and the build it replaced, if one was serving.</summary>
public sealed record BuildPublishedDetail
{
    public required string Commit { get; init; }
    public Guid? PreviousBuild { get; init; }
}

public sealed record CompletionRevokedDetail
{
    public required int Attempt { get; init; }
    /// <summary>The commit the build indexes; absent when the build was no longer pending or running.</summary>
    public string? Commit { get; init; }
    public required CompletionRevocationCause Cause { get; init; }
}

/// <summary>
/// The changed artifact storage limits: the volume kind (<c>dedicated</c>, <c>shared</c> or <c>unbounded</c>), the budget and headroom in bytes and the most
/// outstanding completions. The first configuration changes every limit from null.
/// </summary>
public sealed record StorageLimitsChangedDetail
{
    public AuditChange<string?>? Volume { get; init; }
    public AuditChange<long?>? BudgetBytes { get; init; }
    public AuditChange<long?>? HeadroomBytes { get; init; }
    public AuditChange<int?>? MaximumOutstanding { get; init; }
    public AuditChange<int?>? MaximumOutstandingPerTenant { get; init; }
}

public sealed record RevisionDetail { public required long Revision { get; init; } }

/// <summary>The revocation watermark: certificates issued before it are refused.</summary>
public sealed record EngineNodeRevokedDetail { public required DateTimeOffset RevokedBefore { get; init; } }

public sealed record FindingDismissedDetail { public required string Reason { get; init; } }

/// <summary>The dismissal reason the reopening cleared; the comment is not recorded.</summary>
public sealed record FindingReopenedDetail { public required string Reason { get; init; } }

public sealed record FindingMergedDetail
{
    public required long Into { get; init; }
    public string? Dismissal { get; init; }
}

public sealed record FindingSplitDetail { public required long From { get; init; } }

public sealed record ProfileVersionDetail { public required int Version { get; init; } }

public sealed record ProfileAvailabilityDetail
{
    public required bool AllMembers { get; init; }
    public required int Groups { get; init; }
}

public sealed record AiLimitsChangedDetail
{
    public AuditChange<decimal?>? TenantMonthlyLimit { get; init; }
    public AuditChange<decimal?>? ActorMonthlyLimit { get; init; }
    /// <summary>The override of the referenced member.</summary>
    public AuditChange<decimal?>? ActorOverride { get; init; }
}

/// <summary>Corfedo AI over one client channel ("api" or "mcp") after the change; the referenced profile is the channel's profile.</summary>
public sealed record AiClientAgentChangedDetail
{
    public required string Channel { get; init; }
    public required bool Enabled { get; init; }
}

/// <summary>
/// The changed fields of an AI provider connection; the key is never recorded, only whether it was replaced. Settings are the endpoint,
/// region, project or deployment the provider is reached at.
/// </summary>
public sealed record AiProviderChangedDetail
{
    public AuditChange<string>? Name { get; init; }
    public bool SettingsChanged { get; init; }
    public bool CredentialReplaced { get; init; }
}

/// <summary>Models of a replaced price schedule or model limit list, counted: added, removed, and kept with different values.</summary>
public sealed record AiProviderModelsChangedDetail
{
    public required int ModelsAdded { get; init; }
    public required int ModelsRemoved { get; init; }
    public required int ModelsChanged { get; init; }
}

/// <summary>The previous default profile; the new one is the <c>Profile</c> reference.</summary>
public sealed record AiDefaultProfileChangedDetail { public Guid? PreviousProfile { get; init; } }

/// <summary>How the instructions changed; their text is not recorded.</summary>
public sealed record AiInstructionsChangedDetail { public required InstructionsChange Change { get; init; } }

public sealed record RunStartedDetail { public required int ProfileVersion { get; init; } }

public sealed record RunCancelRequestedDetail { public required int RunningInstances { get; init; } }

public sealed record ConversationDeletedDetail { public Guid? CancelledRun { get; init; } }

/// <summary>
/// Changed settings by name: for an installation <c>profile</c>, <c>selection</c>, <c>channels</c>, <c>channel_mode</c>, and Teams' <c>personal_chat_threads</c>; for an app's
/// credentials <c>app_id</c>, <c>client_id</c>, <c>client_secret</c>, <c>signing_secret</c>, <c>app_token</c>.
/// </summary>
public sealed record IntegrationChangedDetail { public required IReadOnlyList<string> Fields { get; init; } }
public sealed record IntegrationUninstalledDetail { public required int Links { get; init; } }
public sealed record IntegrationAccountLinkedDetail { public required string ExternalUserId { get; init; } }
public sealed record IntegrationAccountUnlinkedDetail
{
    public required string ExternalUserId { get; init; }
    public required AccountUnlinkCause Cause { get; init; }
}

/// <summary>Levels of another actor's run disclosed through the Every run path: <c>content</c>, <c>system_prompt</c>.</summary>
public sealed record AgentTraceContentViewedDetail
{
    public required IReadOnlyList<string> Levels { get; init; }
    /// <summary>The trace node whose content was read; null for the run's trace or a list row.</summary>
    public string? Node { get; init; }
}

/// <summary>
/// The filters of an audit log read without a cursor: categories as snake-case names, empty for every category; the kind <c>change</c> or
/// <c>activity</c>; the time range [Since, Until). The filtered person is the <c>Member</c> reference.
/// </summary>
public sealed record AuditViewedDetail
{
    public required IReadOnlyList<string> Categories { get; init; }
    public string? Kind { get; init; }
    public DateTimeOffset? Since { get; init; }
    public DateTimeOffset? Until { get; init; }
}

/// <summary>Writes audit enums as snake-case names.</summary>
public sealed class AuditEnumConverter<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.SnakeCaseLower) where T : struct, Enum;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SessionRevokedDetail))]
[JsonSerializable(typeof(ConnectionRevokedDetail))]
[JsonSerializable(typeof(MembershipAdmittedDetail))]
[JsonSerializable(typeof(RecoveryAppointedDetail))]
[JsonSerializable(typeof(MembershipChangedDetail))]
[JsonSerializable(typeof(MembershipRemovedDetail))]
[JsonSerializable(typeof(GroupChangedDetail))]
[JsonSerializable(typeof(GroupDeletedDetail))]
[JsonSerializable(typeof(RepositoryGrantDetail))]
[JsonSerializable(typeof(RepositoryDeletedDetail))]
[JsonSerializable(typeof(SavedContextChangedDetail))]
[JsonSerializable(typeof(AuditChange<string>))]
[JsonSerializable(typeof(AuditChange<IReadOnlyList<string>?>))]
[JsonSerializable(typeof(AllowedSignInChangedDetail))]
[JsonSerializable(typeof(ScimDirectoryCreatedDetail))]
[JsonSerializable(typeof(ScimDirectoryDetachedDetail))]
[JsonSerializable(typeof(ScimDirectoryProvenDetail))]
[JsonSerializable(typeof(ScimCredentialDetail))]
[JsonSerializable(typeof(ScimUserProvisionedDetail))]
[JsonSerializable(typeof(ScimUserChangedDetail))]
[JsonSerializable(typeof(ScimHandoverDetail))]
[JsonSerializable(typeof(SignInConnectionCreatedDetail))]
[JsonSerializable(typeof(SignInConnectionChangedDetail))]
[JsonSerializable(typeof(SignInConnectionRevisionDetail))]
[JsonSerializable(typeof(SignInConnectionManagedDetail))]
[JsonSerializable(typeof(SignInConnectionRemovedDetail))]
[JsonSerializable(typeof(ServiceAccountCreatedDetail))]
[JsonSerializable(typeof(ServiceAccountChangedDetail))]
[JsonSerializable(typeof(ApiKeyCreatedDetail))]
[JsonSerializable(typeof(ClientPolicyChangedDetail))]
[JsonSerializable(typeof(ApiKeyPolicyChangedDetail))]
[JsonSerializable(typeof(ForgeConnectionCreatedDetail))]
[JsonSerializable(typeof(ForgeConnectionChangedDetail))]
[JsonSerializable(typeof(AiProviderChangedDetail))]
[JsonSerializable(typeof(ClientDocumentDetail))]
[JsonSerializable(typeof(ConnectionAuthorizedDetail))]
[JsonSerializable(typeof(ClientNotAllowedDetail))]
[JsonSerializable(typeof(ForgeSyncChangedDetail))]
[JsonSerializable(typeof(DiscoveryRuleCreatedDetail))]
[JsonSerializable(typeof(DiscoveryRuleChangedDetail))]
[JsonSerializable(typeof(RepositoryConfigurationChangedDetail))]
[JsonSerializable(typeof(DiscoveryPageDetail))]
[JsonSerializable(typeof(BuildAttemptDetail))]
[JsonSerializable(typeof(BuildFailureDetail))]
[JsonSerializable(typeof(StorageLimitsChangedDetail))]
[JsonSerializable(typeof(BuildPublishedDetail))]
[JsonSerializable(typeof(CompletionRevokedDetail))]
[JsonSerializable(typeof(RevisionDetail))]
[JsonSerializable(typeof(EngineNodeRevokedDetail))]
[JsonSerializable(typeof(FindingDismissedDetail))]
[JsonSerializable(typeof(FindingReopenedDetail))]
[JsonSerializable(typeof(FindingMergedDetail))]
[JsonSerializable(typeof(FindingSplitDetail))]
[JsonSerializable(typeof(ProfileVersionDetail))]
[JsonSerializable(typeof(ProfileAvailabilityDetail))]
[JsonSerializable(typeof(AiLimitsChangedDetail))]
[JsonSerializable(typeof(AiClientAgentChangedDetail))]
[JsonSerializable(typeof(AiProviderModelsChangedDetail))]
[JsonSerializable(typeof(AiDefaultProfileChangedDetail))]
[JsonSerializable(typeof(AiInstructionsChangedDetail))]
[JsonSerializable(typeof(RunStartedDetail))]
[JsonSerializable(typeof(RunCancelRequestedDetail))]
[JsonSerializable(typeof(ConversationDeletedDetail))]
[JsonSerializable(typeof(AgentTraceContentViewedDetail))]
[JsonSerializable(typeof(AuditViewedDetail))]
[JsonSerializable(typeof(IntegrationChangedDetail))]
[JsonSerializable(typeof(IntegrationUninstalledDetail))]
[JsonSerializable(typeof(IntegrationAccountLinkedDetail))]
[JsonSerializable(typeof(IntegrationAccountUnlinkedDetail))]
internal sealed partial class AuditDetailJson : JsonSerializerContext;

/// <summary>The names audit details record for enum values: snake case, as audit enums serialize.</summary>
public static class AuditNames
{
    public static string Of<T>(T value) where T : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
}
