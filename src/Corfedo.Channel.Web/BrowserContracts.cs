using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

public sealed record BrowserPersonalApiKeyPolicy
{
    public required bool Enabled { get; init; }
    public required TimeSpan DefaultLifetime { get; init; }
    public required TimeSpan MaximumLifetime { get; init; }
}

/// <summary>The workspace of the request host and the methods its sign-in page offers.</summary>
public sealed record BrowserSignIn
{
    public required string Name { get; init; }
    public required IReadOnlyList<BrowserSignInMethod> Methods { get; init; }
}
public sealed record BrowserSignInMethod
{
    public required Guid ConnectionId { get; init; }
    public required string Label { get; init; }
    public required BrowserSignInKind Kind { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSignInKind>))]
public enum BrowserSignInKind { Oidc }
public sealed record BrowserSession
{
    public required Guid ActorId { get; init; }
    public required Guid SessionId { get; init; }
    /// <summary>The sign-in connection the session was created through.</summary>
    public required Guid ConnectionId { get; init; }
    public required string SecurityContext { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required bool SingleTenant { get; init; }
    /// <summary>The workspace of the request host, which the session was created for.</summary>
    public required Guid TenantId { get; init; }
    /// <summary>The actor's active memberships, by name, with each workspace's canonical origin; at most 100.</summary>
    public required IReadOnlyList<BrowserWorkspace> Workspaces { get; init; }
    /// <summary>
    /// The actor's standing in the host's workspace; null without a membership, or with a removed one that a directory did not remove, when sign-in
    /// did not admit them.
    /// </summary>
    public BrowserMemberStanding? Standing { get; init; }
    /// <summary>The actor's name in the host's workspace, from their identity provider; null when no provider supplied one.</summary>
    public string? DisplayName { get; init; }
    /// <summary>The email of the identity the session signed in through; null when the provider supplied none.</summary>
    public string? Email { get; init; }
    /// <summary>The workspace finder, which reaches workspaces not listed; null on a single-tenant installation.</summary>
    public string? FinderOrigin { get; init; }
    public required string AntiforgeryToken { get; init; }
}
public sealed record BrowserWorkspace
{
    public required Guid TenantId { get; init; }
    public required string Name { get; init; }
    /// <summary>The workspace's canonical origin, such as <c>https://acme.corfedo.app/</c>.</summary>
    public required string Origin { get; init; }
}
public sealed record BrowserWorkspaceAddress
{
    /// <summary>The workspace's canonical origin.</summary>
    public required string Origin { get; init; }
}
public sealed record BrowserTenantSlug
{
    public required string Slug { get; init; }
}
public sealed record BrowserTenantSlugChanged
{
    public required string Slug { get; init; }
    /// <summary>The workspace's new canonical origin; the browser signs in again there.</summary>
    public required string Origin { get; init; }
}
public sealed record BrowserTenantOverview
{
    public required Guid TenantId { get; init; }
    public required string Name { get; init; }
    public required string AccessRevision { get; init; }
    public required IReadOnlyList<string> Permissions { get; init; }
    /// <summary>Whether the caller may request search diagnostics.</summary>
    public required bool SearchDiagnosticsAllowed { get; init; }
    /// <summary>The tenant setting; present when the caller may change it.</summary>
    public BrowserSearchDiagnosticsSetting? SearchDiagnostics { get; init; }
    public required BrowserBaseRepositoryRole BaseRepositoryRole { get; init; }
    /// <summary>Repository permissions the caller holds on at least one repository.</summary>
    public required IReadOnlyList<string> RepositoryPermissions { get; init; }
    /// <summary>Whether audit readers see network addresses; present when the caller may change it.</summary>
    public bool? ShowNetworkAddresses { get; init; }
    /// <summary>Credential masking; present when the caller may change it.</summary>
    public BrowserCredentialMasking? CredentialMasking { get; init; }
    /// <summary>The deployment's audit retention; present when the caller may change settings.</summary>
    public BrowserAuditRetention? AuditRetention { get; init; }
}
/// <summary>How long the deployment keeps the activity log; no retention keeps it indefinitely.</summary>
public sealed record BrowserAuditRetention
{
    public TimeSpan? Retention { get; init; }
}
/// <summary>Whether builds mask credentials (the effective value) and whether the installation forces masking on.</summary>
public sealed record BrowserCredentialMasking
{
    public required bool Enabled { get; init; }
    public required bool Forced { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSearchDiagnosticsSetting>))]
public enum BrowserSearchDiagnosticsSetting { None, Administrators, Everyone }
public sealed record BrowserSearchDiagnosticsChange
{
    public required BrowserSearchDiagnosticsSetting Setting { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserMemberRole>))]
public enum BrowserMemberRole { Member, Administrator }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserMemberState>))]
public enum BrowserMemberState { Active, Suspended }
/// <summary>
/// A member's standing: active, suspended in the workspace, deactivated by the directory that manages the membership, or not provisioned in a
/// directory that requires provisioning.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserMemberStanding>))]
public enum BrowserMemberStanding { Active, Suspended, DirectoryDeactivated, NotProvisioned, RemovedByDirectory }
/// <summary>
/// A member's status: Active with access to the workspace, otherwise what withholds it: a suspension in the workspace, deactivation by the
/// managing directory, a directory that requires provisioning without a user for the member, or the disabled account.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserMemberStatus>))]
public enum BrowserMemberStatus { Active, Suspended, DirectoryDeactivated, NotProvisioned, AccountDisabled }
/// <summary>The provisioning directory that manages a member, labelled by its sign-in connection and identity provider.</summary>
public sealed record BrowserMemberDirectory
{
    public required Guid DirectoryId { get; init; }
    public required string ConnectionName { get; init; }
    public required BrowserSignInTemplate Preset { get; init; }
    public required Guid ConnectionId { get; init; }
}
public sealed record BrowserMember
{
    public required Guid ActorId { get; init; }
    public required string DisplayName { get; init; }
    public required bool IsServiceAccount { get; init; }
    /// <summary>Active alone with access to the workspace, otherwise each condition that withholds it.</summary>
    public required IReadOnlyList<BrowserMemberStatus> Status { get; init; }
    public required BrowserMemberRole Role { get; init; }
    public required BrowserPersonalApiKeyOverride PersonalApiKeys { get; init; }
    public string? Email { get; init; }
    /// <summary>The connection of the member's last sign-in; null for service accounts and before the first sign-in.</summary>
    public string? SignInConnectionName { get; init; }
    public DateTimeOffset? LastSignInAt { get; init; }
    public required IReadOnlyList<BrowserMemberGroup> Groups { get; init; }
    /// <summary>When the member was removed; set only in the listing of removed members.</summary>
    public DateTimeOffset? RemovedAt { get; init; }
    /// <summary>The directory that alone activates, deactivates and removes the member.</summary>
    public BrowserMemberDirectory? ManagingDirectory { get; init; }
}
public sealed record BrowserMemberGroup
{
    public required Guid GroupId { get; init; }
    public required string Name { get; init; }
    /// <summary>Who manages the group's members; administrators change only a manual group's.</summary>
    public BrowserGroupSource Source { get; init; }
}
public sealed record BrowserMemberPage
{
    public required IReadOnlyList<BrowserMember> Members { get; init; }
    public required string AccessRevision { get; init; }
    public string? NextCursor { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDirectoryKind>))]
public enum BrowserDirectoryKind { User, ServiceAccount, Group }
/// <summary>A member or group found by directory search; a null name renders as an unnamed account.</summary>
public sealed record BrowserDirectoryEntry
{
    public required BrowserDirectoryKind Kind { get; init; }
    public required Guid Id { get; init; }
    public string? Name { get; init; }
}
public sealed record BrowserDirectoryPage
{
    public required IReadOnlyList<BrowserDirectoryEntry> Entries { get; init; }
    public string? NextCursor { get; init; }
}
public sealed record BrowserMemberChange
{
    public required BrowserMemberRole Role { get; init; }
    public required BrowserMemberState State { get; init; }
    public required string ExpectedAccessRevision { get; init; }
}
public sealed record BrowserMemberRemove
{
    public required string ExpectedAccessRevision { get; init; }
}
public sealed record BrowserAccessChanged
{
    public required string AccessRevision { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserClientConnectionScope>))]
public enum BrowserClientConnectionScope { Own, Tenant }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserClientConnectionStatus>))]
public enum BrowserClientConnectionStatus { Active, Revoked, Expired }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserClientConnectionKind>))]
public enum BrowserClientConnectionKind { Interactive, ApiKey }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserClientConnectionActorKind>))]
public enum BrowserClientConnectionActorKind { User, ServiceAccount }
public sealed record BrowserClientConnection
{
    public required Guid ClientConnectionId { get; init; }
    public required Guid ActorId { get; init; }
    public required string ClientId { get; init; }
    public required string Resource { get; init; }
    public required BrowserClientConnectionKind Kind { get; init; }
    public required BrowserClientConnectionActorKind ActorKind { get; init; }
    public string? Label { get; init; }
    public required IReadOnlyList<string> KeyIds { get; init; }
    public required BrowserConnectionRepositorySelection RepositorySelection { get; init; }
    public required Guid CreatedByActorId { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    public required BrowserClientConnectionStatus Status { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public DateTimeOffset? LastUsedAt { get; init; }
    public required string Revision { get; init; }
    // Interactive connections: the catalogue name of the client ID, else the name from its metadata document.
    public string? ClientName { get; init; }
    // API keys: the key's own allowed networks; null when only the workspace list applies.
    public IReadOnlyList<string>? Networks { get; init; }
}
public sealed record BrowserClientConnectionPage
{
    public required IReadOnlyList<BrowserClientConnection> Connections { get; init; }
    public string? NextCursor { get; init; }
}
public sealed record BrowserClientConnectionRevoked
{
    public required Guid ClientConnectionId { get; init; }
    public required bool Revoked { get; init; }
    public required string Revision { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserMcpClientSelection>))]
public enum BrowserMcpClientSelection { All, Selected }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserChannelAccess>))]
public enum BrowserChannelAccess { AllMembers, Groups, Off }
public sealed record BrowserClientAccessGroup
{
    public required Guid GroupId { get; init; }
    public required string Name { get; init; }
}
public sealed record BrowserClientCatalogueItem
{
    public required string Name { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyList<string> ClientIds { get; init; }
}
public sealed record BrowserClientAccess
{
    // Whether the channel is open to the caller: to every member or to a group the caller belongs to.
    public required bool ApiEnabled { get; init; }
    public required bool McpEnabled { get; init; }
    public required BrowserMcpClientSelection McpClients { get; init; }
    // Catalogue names of the selected clients, with Selected.
    public required IReadOnlyList<string> SelectedCatalogueClients { get; init; }
    // Whether custom client ID URLs are selected, with Selected.
    public required bool CustomClientsSelected { get; init; }
}
public sealed record BrowserClientPolicy
{
    public required BrowserChannelAccess ApiAccess { get; init; }
    // With Groups; deleted groups are left out.
    public required IReadOnlyList<BrowserClientAccessGroup> ApiGroups { get; init; }
    public required BrowserChannelAccess McpAccess { get; init; }
    public required IReadOnlyList<BrowserClientAccessGroup> McpGroups { get; init; }
    public required BrowserMcpClientSelection McpClients { get; init; }
    // Catalogue names and custom client ID URLs, with Selected.
    public required IReadOnlyList<string> SelectedMcpClients { get; init; }
    public required IReadOnlyList<BrowserClientCatalogueItem> Catalogue { get; init; }
    public required string Revision { get; init; }
    // The groups the caller belongs to, to warn before a change closes a channel to them.
    public required IReadOnlyList<Guid> CallerGroups { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserClientPolicySet
{
    public required BrowserChannelAccess ApiAccess { get; init; }
    // With Groups: 1–100 groups; empty otherwise.
    public required IReadOnlyList<Guid> ApiGroups { get; init; }
    public required BrowserChannelAccess McpAccess { get; init; }
    public required IReadOnlyList<Guid> McpGroups { get; init; }
    public required BrowserMcpClientSelection McpClients { get; init; }
    public required IReadOnlyList<string> SelectedMcpClients { get; init; }
    // Decimal revision of the policy being replaced; "0" when the workspace has none.
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserNetworkPolicy
{
    // Null when the workspace has no network allowlist.
    public IReadOnlyList<string>? Networks { get; init; }
    public required string Revision { get; init; }
    // The caller's address as Corfedo sees it: the connection address or the one a trusted proxy forwarded.
    public string? CurrentAddress { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserNetworkPolicySet
{
    // Null turns the allowlist off.
    public IReadOnlyList<string>? Networks { get; init; }
    // Decimal revision of the list being replaced; "0" when the workspace has none.
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserFailure
{
    public required string Error { get; init; }
    public required string Message { get; init; }
    // network_not_allowed: the caller's address as Corfedo sees it.
    public string? Address { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserServiceAccountRole>))]
public enum BrowserServiceAccountRole { RepositoryAdministrator, RepositoryReader }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserServiceAccountState>))]
public enum BrowserServiceAccountState { Active, Disabled }
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserServiceAccountCreate
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required IReadOnlyList<BrowserServiceAccountRole> TenantRoles { get; init; }
    public required IReadOnlyList<string> RepositoryReaderIds { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserServiceAccountChange
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required BrowserServiceAccountState State { get; init; }
    public required IReadOnlyList<BrowserServiceAccountRole> TenantRoles { get; init; }
    public required IReadOnlyList<string> RepositoryReaderIds { get; init; }
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserServiceAccount
{
    public required Guid ActorId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required BrowserServiceAccountState State { get; init; }
    public required IReadOnlyList<BrowserServiceAccountRole> TenantRoles { get; init; }
    public required IReadOnlyList<string> RepositoryReaderIds { get; init; }
    public required int KeyCount { get; init; }
    public required Guid CreatedByActorId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string Revision { get; init; }
}
public sealed record BrowserServiceAccountPage
{
    public required IReadOnlyList<BrowserServiceAccount> ServiceAccounts { get; init; }
    public string? NextCursor { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserRepositorySelectionMode>))]
public enum BrowserRepositorySelectionMode { All, Only }
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserRepositorySelection
{
    public required BrowserRepositorySelectionMode Mode { get; init; }
    public required IReadOnlyList<string> RepositoryIds { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserPersonalApiKeyCreate
{
    public required string Label { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    public required BrowserRepositorySelection RepositorySelection { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required Corfedo.Contracts.Identity.ApiKeyPublicKey PublicKey { get; init; }
    // Networks the key may be used from; null allows every network the workspace allows.
    public IReadOnlyList<string>? Networks { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserServiceAccountApiKeyCreate
{
    public required string Label { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    public required BrowserRepositorySelection RepositorySelection { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public required Corfedo.Contracts.Identity.ApiKeyPublicKey PublicKey { get; init; }
    // Networks the key may be used from; null allows every network the workspace allows.
    public IReadOnlyList<string>? Networks { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserApiKeyPublicKeysReplace
{
    public required IReadOnlyList<string> RetainKeyIds { get; init; }
    public required IReadOnlyList<Corfedo.Contracts.Identity.ApiKeyPublicKey> AddPublicKeys { get; init; }
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserApiKeyCreated
{
    public required Guid ClientConnectionId { get; init; }
    public required string ClientId { get; init; }
    public required string KeyId { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required Uri ApiBaseUri { get; init; }
    public required string Label { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public required string Revision { get; init; }
    public IReadOnlyList<string>? Networks { get; init; }
}
public sealed record BrowserApiKeyKeysChanged
{
    public required Guid ClientConnectionId { get; init; }
    public required IReadOnlyList<string> KeyIds { get; init; }
    public required string Revision { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserApiKeyNetworksSet
{
    // Null removes the key's own list.
    public IReadOnlyList<string>? Networks { get; init; }
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserApiKeyNetworksChanged
{
    public required Guid ClientConnectionId { get; init; }
    public IReadOnlyList<string>? Networks { get; init; }
    public required string Revision { get; init; }
}
public sealed record BrowserApiKeyRepositoryChoice
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
}
public sealed record BrowserApiKeyRepositoryPage
{
    public required IReadOnlyList<BrowserApiKeyRepositoryChoice> Repositories { get; init; }
    public string? NextCursor { get; init; }
    /// <summary>For a service account's key, on the first page: its repositories the caller cannot see.</summary>
    public int? HiddenRepositoryCount { get; init; }
}

public sealed record BrowserApiKeyRepositoryCheck
{
    public Guid? ActorId { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    public required IReadOnlyList<string> RepositoryIds { get; init; }
}

/// <summary>The checked repositories that a key with the checked permissions may not be limited to.</summary>
public sealed record BrowserApiKeyRepositoryCheckResult
{
    public required IReadOnlyList<string> UnavailableRepositoryIds { get; init; }
}

public sealed record BrowserConnectionRepositorySelection
{
    public required BrowserRepositorySelectionMode Mode { get; init; }
    public required int Count { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserTenantApiKeySetting>))]
public enum BrowserTenantApiKeySetting { Inherit, Enabled, Disabled }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserPersonalApiKeyOverride>))]
public enum BrowserPersonalApiKeyOverride { Inherit, Allowed, Denied }
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserTenantApiKeyPolicySet
{
    public required BrowserTenantApiKeySetting PersonalApiKeys { get; init; }
    public int? PersonalMaxLifetimeDays { get; init; }
    public int? ServiceMaxLifetimeDays { get; init; }
    public required string ExpectedRevision { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserMemberApiKeyPolicySet
{
    public required BrowserPersonalApiKeyOverride PersonalApiKeys { get; init; }
    public required string ExpectedAccessRevision { get; init; }
}
public sealed record BrowserApiKeyPolicy
{
    public required BrowserTenantApiKeySetting PersonalApiKeys { get; init; }
    public double? PersonalMaxLifetimeDays { get; init; }
    public double? ServiceMaxLifetimeDays { get; init; }
    public required bool PersonalKeysEnabled { get; init; }
    public required TimeSpan PersonalDefaultLifetime { get; init; }
    public required TimeSpan PersonalMaximumLifetime { get; init; }
    public TimeSpan? ServiceMaximumLifetime { get; init; }
    public required BrowserPersonalApiKeyPolicy InstallationDefaults { get; init; }
    public required string Revision { get; init; }
}
public sealed record BrowserMemberApiKeyPolicyChanged
{
    public required Guid ActorId { get; init; }
    public required BrowserPersonalApiKeyOverride PersonalApiKeys { get; init; }
    public required string AccessRevision { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserScopeNameTarget>))]
public enum BrowserScopeNameTarget { Repositories, Contexts, All, Owners }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserScopeNameKind>))]
public enum BrowserScopeNameKind { Repository, Context, Owner }
/// <summary>A repository, saved context or owner whose name starts with the prefix. Repositories carry their ID, provider and forge host; contexts their ID;
/// owners the number of repositories in the namespace.</summary>
public sealed record BrowserScopeName
{
    public required BrowserScopeNameKind Kind { get; init; }
    public required string Name { get; init; }
    public string? RepositoryId { get; init; }
    public string? Provider { get; init; }
    public string? ForgeHost { get; init; }
    public Guid? ContextId { get; init; }
    /// <summary>For a context: the caller's own or the workspace's, which the name resolves to.</summary>
    public BrowserContextOwner? Owner { get; init; }
    public int? RepositoryCount { get; init; }
}
public sealed record BrowserScopeNamePage
{
    public required IReadOnlyList<BrowserScopeName> Matches { get; init; }
}
/// <summary>A repository the caller can identify, by canonical name, and whether the caller can read its code.</summary>
public sealed record BrowserRepositoryChoice
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
    public required string Provider { get; init; }
    public required string ForgeHost { get; init; }
    public required bool CodeReadable { get; init; }
}
public sealed record BrowserRepositoryChoicePage
{
    public required IReadOnlyList<BrowserRepositoryChoice> Repositories { get; init; }
    public string? NextCursor { get; init; }
}
