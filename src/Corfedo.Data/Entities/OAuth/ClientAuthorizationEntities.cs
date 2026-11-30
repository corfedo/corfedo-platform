namespace Corfedo.Data.Entities.OAuth;

public enum RepositorySelectionMode { All, Only }

public enum ClientConnectionKind { Interactive, ApiKey }

/// <summary>
/// Product-owned binding of one independent client connection to its framework authorization. The framework
/// authorization and tokens own protocol lifecycle status; this row owns tenant, actor, client, resource, the
/// capability ceiling, per-connection evidence and deadlines.
/// </summary>
public sealed class ClientConnection
{
    public Guid ClientConnectionId { get; set; }
    public Guid AuthorizationId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public string ClientId { get; set; } = "";
    public string Resource { get; set; } = "";
    public ClientConnectionKind Kind { get; set; }
    public RepositorySelectionMode RepositorySelection { get; set; }
    public string[] CapabilityCeiling { get; set; } = [];
    // Interactive connections only: the upstream connection and verified evidence of the authentication that created it.
    public Guid? UpstreamConnectionId { get; set; }
    public long? UpstreamIdentityRevision { get; set; }
    public DateTimeOffset? AuthenticatedAt { get; set; }
    public string? AuthenticationContextClass { get; set; }
    public string[] AuthenticationMethods { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public string? Label { get; set; }
    public Guid CreatedByActorId { get; set; }
    public DateTimeOffset? AbsoluteExpiresAt { get; set; }
    public string? DpopJkt { get; set; }
    public DateTimeOffset? AuthenticationExpiresAt { get; set; }
    public DateTimeOffset? InactivityExpiresAt { get; set; }
    // Last committed code/refresh redemption; current inactivity policy applies from this time (creation before first redemption).
    public DateTimeOffset? LastUsedAt { get; set; }
    // API keys only: the networks the key may be used from, within the workspace allowlist; null when only the workspace allowlist applies.
    public global::System.Net.IPNetwork[]? AllowedNetworks { get; set; }
    /// <summary>The membership's credential revision when the connection was issued; it is usable only while it is current.</summary>
    public long CredentialRevision { get; set; } = 1;
    public long Revision { get; set; } = 1;
}

/// <summary>Reusable consent, matched on actor, tenant, client, resource and compatible capabilities.</summary>
public sealed class ClientConsent
{
    public Guid ConsentId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public string ClientId { get; set; } = "";
    public string Resource { get; set; } = "";
    public string[] Capabilities { get; set; } = [];
    public DateTimeOffset GrantedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public enum ApiKeyPolicySetting { Inherit, Enabled, Disabled }

public enum McpClientMode { All, Selected }

/// <summary>Who may connect clients on a channel: every member, members of the policy's groups for that channel, or nobody.</summary>
public enum ChannelAccessMode { AllMembers, Groups, Off }

public enum ClientPolicyChannel { Api, Mcp }

/// <summary>
/// Tenant limits for interactive connections and API keys, and the workspace client policy: who may connect on the API and MCP channels
/// and the MCP clients members may authorize. Absent limits use installation defaults; an absent row admits both channels to every member
/// and every MCP client.
/// </summary>
public sealed class TenantClientPolicy
{
    public ChannelAccessMode ApiAccess { get; set; }
    public ChannelAccessMode McpAccess { get; set; }
    public McpClientMode McpClients { get; set; }
    /// <summary>With <see cref="McpClientMode.Selected"/>: client catalogue names and custom client ID URLs.</summary>
    public string[] SelectedMcpClients { get; set; } = [];
    public ApiKeyPolicySetting PersonalApiKeys { get; set; }
    public int? PersonalApiKeyMaxLifetimeSeconds { get; set; }
    public int? ServiceApiKeyMaxLifetimeSeconds { get; set; }
    public Guid TenantId { get; set; }
    public int? MaxAuthenticationAgeSeconds { get; set; }
    public int? ConnectionLifetimeSeconds { get; set; }
    public int? InactivityExpirySeconds { get; set; }
    public string? RequiredAuthenticationContextClass { get; set; }
    public string? RequiredAuthenticationMethod { get; set; }
    public long Revision { get; set; } = 1;
}

/// <summary>A group whose members may connect on a channel whose access is <see cref="ChannelAccessMode.Groups"/>.</summary>
public sealed class TenantClientPolicyGroup
{
    public Guid TenantId { get; set; }
    public ClientPolicyChannel Channel { get; set; }
    public Guid GroupId { get; set; }
}

/// <summary>Single-use ledger for completed authorization interactions, so one consent form cannot be completed twice.</summary>
public sealed class AuthorizationInteractionUse
{
    public Guid InteractionId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>
/// New metadata document clients materialized installation-wide in one fixed window; issuers increment it atomically before resolving
/// a client ID without an application row.
/// </summary>
public sealed class ClientRegistrationWindow
{
    public DateTimeOffset WindowStart { get; set; }
    public int Count { get; set; }
}

/// <summary>Replay arbitration for private-key client assertions. Not token authority.</summary>
public sealed class ClientAssertionUse
{
    public string ClientId { get; set; } = "";
    public string Jti { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class ClientConnectionRepository
{
    public Guid TenantId { get; set; }
    public Guid ClientConnectionId { get; set; }
    public long RepositoryId { get; set; }
}

/// <summary>Replay arbitration for DPoP proofs at the token endpoint.</summary>
public sealed class DpopProofUse
{
    public string Jkt { get; set; } = "";
    public string Jti { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}
