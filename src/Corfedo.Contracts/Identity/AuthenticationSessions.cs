namespace Corfedo.Contracts.Identity;

public sealed record SessionReference
{
    public required Guid SessionId { get; init; }
    public required Guid ActorId { get; init; }
    public required Guid ConnectionId { get; init; }
}

public sealed record CurrentSession
{
    public required SessionReference Reference { get; init; }
    public required long ActorSecurityRevision { get; init; }
    public required long SessionRevision { get; init; }
    /// <summary>The upstream connection's identity revision the session was created at.</summary>
    public long IdentityRevision { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    // Upstream authentication evidence the provider supplied for this session; never derived from local sign-in time.
    public DateTimeOffset? UpstreamAuthenticatedAt { get; init; }
    public string? UpstreamAcr { get; init; }
    public IReadOnlyList<string> UpstreamAmr { get; init; } = [];
}

public interface IAuthenticationSessions
{
    /// <summary>
    /// Admits the session on its workspace's host: current, created for <paramref name="tenantId"/>, through an enabled connection of the
    /// tenant's allowed set. Null otherwise. A current session whose request <paramref name="address"/> the workspace's network allowlist
    /// excludes fails with <see cref="Execution.FailureCode.NetworkNotAllowed"/>.
    /// </summary>
    Task<CurrentSession?> RequireTenantSessionAsync(SessionReference reference, Guid tenantId, System.Net.IPAddress? address,
        CancellationToken cancellationToken = default);

    /// <summary>The admitted session with the actor's workspaces; null when the session is not admitted on the tenant's host.</summary>
    Task<BrowserSessionContext?> GetBrowserContextAsync(SessionReference reference, Guid tenantId, CancellationToken cancellationToken = default);
    /// <summary>The workspace name and the connections a browser may sign in through; null when the tenant is not active.</summary>
    Task<WorkspaceSignIn?> GetSignInAsync(Guid tenantId, CancellationToken cancellationToken = default);
    /// <summary>A current session created for the tenant, before the tenant's connection policy is applied.</summary>
    Task<CurrentSession?> GetAsync(SessionReference reference, Guid tenantId, CancellationToken cancellationToken = default);
    /// <summary>Signs the session out; the sign-out request's origin is recorded on its audit entry.</summary>
    Task RevokeAsync(SessionReference reference, Execution.RequestOrigin origin, CancellationToken cancellationToken = default);
}

public sealed record BrowserTenantChoice
{
    public required Guid TenantId { get; init; }
    public required string Name { get; init; }
    public required string Slug { get; init; }
}

public sealed record WorkspaceSignIn
{
    public required string Name { get; init; }
    /// <summary>The enabled connections of the workspace's allowed set, the preferred one first, then by name.</summary>
    public required IReadOnlyList<WorkspaceSignInConnection> Connections { get; init; }
}

public sealed record WorkspaceSignInConnection
{
    public required Guid ConnectionId { get; init; }
    public required string Name { get; init; }
    public required bool Preferred { get; init; }
}

/// <summary>
/// A member's standing in a workspace: active, suspended in the workspace, deactivated by the directory that manages the membership, not
/// provisioned in a directory that requires provisioning, or removed when a directory deleted the person, which only that directory undoes.
/// </summary>
public enum MemberStanding { Active, Suspended, DirectoryDeactivated, NotProvisioned, RemovedByDirectory }

public sealed record BrowserSessionContext
{
    /// <summary>The most workspaces listed; further memberships are reached through the workspace finder.</summary>
    public const int WorkspaceLimit = 100;
    public required CurrentSession Session { get; init; }
    public required bool SingleTenant { get; init; }
    /// <summary>The actor's active memberships in active workspaces, by name.</summary>
    public required IReadOnlyList<BrowserTenantChoice> Workspaces { get; init; }
    /// <summary>
    /// The actor's standing in the session's workspace; null without a membership, or with a removed one that a directory did not remove.
    /// </summary>
    public MemberStanding? Standing { get; init; }
    /// <summary>The actor's name in the session's workspace, from their identity provider; null when no provider supplied one.</summary>
    public string? DisplayName { get; init; }
    /// <summary>The email of the identity the session signed in through; null when the provider supplied none.</summary>
    public string? Email { get; init; }
}

/// <summary>Admits a new session's actor to its workspace through the issuer's Gateway client, with the sign-in's flow as the origin.</summary>
public interface IWorkspaceAdmission
{
    Task AdmitAsync(SessionReference session, Guid tenantId, Execution.RequestOrigin origin, Execution.InvocationChannel flow, CancellationToken cancellationToken);
}
