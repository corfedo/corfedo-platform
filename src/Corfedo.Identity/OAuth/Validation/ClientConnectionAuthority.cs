using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Microsoft.EntityFrameworkCore;
using Corfedo.Identity.ApiKeys;
using Corfedo.Runtime.Authorization;

namespace Corfedo.Identity.OAuth.Validation;

/// <summary>Installation defaults and bounds for interactive client connections.</summary>
public sealed record ClientConnectionLimits
{
    public TimeSpan MaxAuthenticationAge { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan ConnectionLifetime { get; init; } = TimeSpan.FromDays(30);
    public TimeSpan InactivityExpiry { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan MinimumAuthenticationAge { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan MaximumAuthenticationAge { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan MinimumLifetime { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan MaximumLifetime { get; init; } = TimeSpan.FromDays(90);
    public TimeSpan MaximumInactivity { get; init; } = TimeSpan.FromDays(30);

    public void Validate()
    {
        if (MinimumAuthenticationAge <= TimeSpan.Zero || MaxAuthenticationAge < MinimumAuthenticationAge || MaxAuthenticationAge > MaximumAuthenticationAge
            || MinimumLifetime <= TimeSpan.Zero || ConnectionLifetime < MinimumLifetime || ConnectionLifetime > MaximumLifetime
            || InactivityExpiry <= TimeSpan.Zero || InactivityExpiry > MaximumInactivity)
            throw new InvalidOperationException("Client connection limits must be positive and within their configured bounds.");
    }

    /// <summary>Applies tenant overrides within the installation bounds.</summary>
    public (TimeSpan AuthenticationAge, TimeSpan Lifetime, TimeSpan Inactivity) Effective(TenantClientPolicy? policy) => (
        Clamp(policy?.MaxAuthenticationAgeSeconds, MaxAuthenticationAge, MinimumAuthenticationAge, MaximumAuthenticationAge),
        Clamp(policy?.ConnectionLifetimeSeconds, ConnectionLifetime, MinimumLifetime, MaximumLifetime),
        Clamp(policy?.InactivityExpirySeconds, InactivityExpiry, TimeSpan.FromMinutes(1), MaximumInactivity));

    private static TimeSpan Clamp(int? seconds, TimeSpan fallback, TimeSpan minimum, TimeSpan maximum) =>
        seconds is { } value ? TimeSpan.FromSeconds(Math.Clamp(value, minimum.TotalSeconds, maximum.TotalSeconds)) : fallback;
}

/// <summary>Current authority of one independent connection, derived from the stored binding and current product policy.</summary>
public sealed record ClientConnectionState
{
    public required Guid ClientConnectionId { get; init; }
    public required Guid AuthorizationId { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public ActorKind? ActorKind { get; init; }
    public required string ClientId { get; init; }
    public required string Resource { get; init; }
    public required ClientConnectionKind Kind { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    public required long Revision { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required ClientConnectionDenial Denial { get; init; }
    public bool IsCurrent => Denial == ClientConnectionDenial.None;
    public override string ToString() => nameof(ClientConnectionState);
}

/// <summary>The stored rows one connection's authority derives from, read together.</summary>
public sealed record ClientConnectionInputs
{
    public required ClientConnection Connection { get; init { field = value; Channel = WorkspaceResources.Channel(value.Resource); } }
    // The channel of the connection's resource, resolved once: a connection's resource never changes.
    public InvocationChannel? Channel { get; private init; }
    public Actor? Actor { get; init; }
    public TenantMembership? Membership { get; init; }
    public Tenant? Tenant { get; init; }
    // Whether the installation admits the connection's tenant (a single-tenant installation admits only its default tenant).
    public bool InstallationAdmitsTenant { get; init; }
    public TenantClientPolicy? Policy { get; init; }
    // Whether the framework authorization is valid; the framework is the protocol lifecycle authority.
    public bool ProtocolValid { get; init; }
    // Interactive connections: the authenticating upstream connection is enabled, current and in the tenant's allowed set.
    public bool UpstreamSatisfied { get; init; }
    // Whether the actor belongs to a group the client policy selects for the connection's channel.
    public bool InSelectedGroup { get; init; }
    // Whether the workspace's SCIM directories permit the member (ProductAccessQueries.DirectoryStandingAsync); read only for product access.
    public bool DirectoryPermits { get; init; } = true;
}

/// <summary>
/// Resolves a connection's current authority with explicit predicates, for trusted identity operations and admission.
/// The workspace client policy admits the connection's client on its resource's channel; interactive capabilities are the consented
/// ceiling, and API keys use their stored ceiling and key policy.
/// The earliest applicable deadline governs. Refresh never advances authentication time or the absolute lifetime.
/// </summary>
public static class ClientConnectionAuthority
{
    public static async Task<ClientConnectionState?> ReadAsync(CorfedoDbContext db, Guid authorizationId, ClientConnectionLimits limits, ApiKeyLimits apiKeys,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var connection = await db.ClientConnectionsInScope().AsNoTracking().SingleOrDefaultAsync(x => x.AuthorizationId == authorizationId, cancellationToken);
        return connection is null ? null : await EvaluateAsync(db, connection, limits, apiKeys, now, cancellationToken);
    }

    public static async Task<ClientConnectionState> EvaluateAsync(CorfedoDbContext db, ClientConnection connection, ClientConnectionLimits limits, ApiKeyLimits apiKeys,
        DateTimeOffset now, CancellationToken cancellationToken) =>
        Evaluate(await ReadInputsAsync(db, connection, cancellationToken) with
        {
            DirectoryPermits = await ProductAccessQueries.DirectoryStandingAsync(db, connection.TenantId, connection.ActorId, cancellationToken)
                == DirectoryStanding.Permitted
        }, limits, apiKeys, now, productAccess: true);

    public static async Task<ClientConnectionInputs> ReadInputsAsync(CorfedoDbContext db, ClientConnection connection, CancellationToken cancellationToken)
    {
        var actor = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .SingleOrDefaultAsync(x => x.ActorId == connection.ActorId, cancellationToken);
        var membership = await db.InScope(db.Memberships).AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == connection.TenantId && x.ActorId == connection.ActorId, cancellationToken);
        var tenant = await db.InScope(db.Tenants).AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == connection.TenantId, cancellationToken);
        var policy = await db.InScope(db.ClientPolicies).AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == connection.TenantId, cancellationToken);
        return new()
        {
            Connection = connection, Actor = actor, Membership = membership, Tenant = tenant, Policy = policy,
            ProtocolValid = await db.Set<OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreAuthorization<Guid>>()
                .IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
                .AnyAsync(x => x.Id == connection.AuthorizationId && x.Status == "valid", cancellationToken),
            InstallationAdmitsTenant = await db.Installations.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
                .AnyAsync(x => x.InstallationId == 1 && (x.SingleTenant != true || x.DefaultTenantId == connection.TenantId), cancellationToken),
            UpstreamSatisfied = connection.Kind == ClientConnectionKind.Interactive && await UpstreamSatisfiesAsync(db, connection, cancellationToken),
            InSelectedGroup = await WorkspaceClientPolicy.InSelectedGroupAsync(db, policy, connection.TenantId, connection.ActorId,
                WorkspaceResources.Channel(connection.Resource), cancellationToken)
        };
    }

    /// <summary>
    /// The connection's authority at <paramref name="now"/>. Without <paramref name="productAccess"/> the actor, membership, directory and
    /// tenant states are not evaluated; the Gateway checks them for every product operation. The membership's credential revision is always
    /// compared with the one the connection was issued at.
    /// </summary>
    public static ClientConnectionState Evaluate(ClientConnectionInputs inputs, ClientConnectionLimits limits, ApiKeyLimits apiKeys,
        DateTimeOffset now, bool productAccess)
    {
        var (connection, actor, membership, policy) = (inputs.Connection, inputs.Actor, inputs.Membership, inputs.Policy);
        // Product policy can only deny further than the protocol status.
        var denial = inputs.ProtocolValid ? ClientConnectionDenial.None : ClientConnectionDenial.Revoked;
        var expires = connection.AbsoluteExpiresAt ?? DateTimeOffset.MaxValue;
        if (denial != ClientConnectionDenial.None) { }
        else if (actor is null || productAccess && actor.State != ActorState.Active
            || !((connection.Kind == ClientConnectionKind.Interactive && actor.Kind == ActorKind.User)
                || (connection.Kind == ClientConnectionKind.ApiKey && actor.Kind is ActorKind.User or ActorKind.ServiceAccount)))
            denial = ClientConnectionDenial.ActorUnavailable;
        // A connection issued before the membership's latest restriction or lift stays unusable, whatever the product access.
        else if (productAccess && (membership is not { State: MembershipState.Active } || !inputs.DirectoryPermits)
            || membership is not null && membership.CredentialRevision != connection.CredentialRevision)
            denial = ClientConnectionDenial.MembershipUnavailable;
        else if (productAccess && (inputs.Tenant is not { State: TenantState.Active } || !inputs.InstallationAdmitsTenant)) denial = ClientConnectionDenial.TenantUnavailable;
        else if (WorkspaceClientPolicy.Denial(policy, connection.ClientId, inputs.Channel, inputs.InSelectedGroup) is { } policyDenial) denial = policyDenial;
        else if (connection.Kind == ClientConnectionKind.Interactive)
        {
            var (age, lifetime, inactivityLimit) = limits.Effective(policy);
            expires = Earliest(expires, connection.CreatedAt + lifetime);
            if (connection.AuthenticatedAt is not { } authenticated) denial = ClientConnectionDenial.AuthenticationTooOld;
            else
            {
                expires = Earliest(expires, authenticated + age);
                if (connection.AuthenticationExpiresAt is { } fixedAuthentication) expires = Earliest(expires, fixedAuthentication);
            }
            var inactivityDeadline = (connection.LastUsedAt ?? connection.CreatedAt) + inactivityLimit;
            if (connection.InactivityExpiresAt is { } inactivity) inactivityDeadline = Earliest(inactivityDeadline, inactivity);
            expires = Earliest(expires, inactivityDeadline);
            if (denial == ClientConnectionDenial.None && !inputs.UpstreamSatisfied) denial = ClientConnectionDenial.UpstreamUnavailable;
            if (denial == ClientConnectionDenial.None && !EvidenceSatisfies(connection, policy)) denial = ClientConnectionDenial.PolicyUnsatisfied;
            if (denial == ClientConnectionDenial.None && expires <= now)
            {
                denial = (connection.LastUsedAt ?? connection.CreatedAt) + inactivityLimit <= now
                    || (connection.InactivityExpiresAt is { } idle && idle <= now)
                    ? ClientConnectionDenial.Inactive
                    : connection.AuthenticatedAt is { } at && at + age <= now
                        ? ClientConnectionDenial.AuthenticationTooOld
                        : ClientConnectionDenial.Expired;
            }
        }
        else
        {
            var effective = ApiKeyPolicy.Effective(apiKeys, policy, membership);
            var maximum = actor.Kind == ActorKind.User ? effective.PersonalMaximumLifetime : effective.ServiceMaximumLifetime;
            if (maximum is { } lifetime) expires = Earliest(expires, connection.CreatedAt + lifetime);
            if (actor.Kind == ActorKind.User && !effective.PersonalKeysEnabled) denial = ClientConnectionDenial.ApiKeysDisabled;
            else if (expires <= now) denial = ClientConnectionDenial.Expired;
        }
        return new()
        {
            ClientConnectionId = connection.ClientConnectionId, AuthorizationId = connection.AuthorizationId, TenantId = connection.TenantId,
            ActorId = connection.ActorId, ActorKind = actor?.Kind, ClientId = connection.ClientId, Resource = connection.Resource, Kind = connection.Kind,
            Capabilities = Array.AsReadOnly(connection.CapabilityCeiling.ToArray()), Revision = connection.Revision, ExpiresAt = expires, Denial = denial
        };
    }

    private static DateTimeOffset Earliest(DateTimeOffset left, DateTimeOffset right) => left <= right ? left : right;

    /// <summary>
    /// The authenticating upstream connection must still be enabled at the identity revision the client connection was created at, and in
    /// the tenant's allowed set.
    /// </summary>
    private static async Task<bool> UpstreamSatisfiesAsync(CorfedoDbContext db, ClientConnection connection, CancellationToken cancellationToken)
    {
        if (connection.UpstreamConnectionId is not { } upstream || connection.UpstreamIdentityRevision is not { } identityRevision) return false;
        return await (from row in db.InScope(db.SignInConnections).AsNoTracking()
                      join allowed in db.InScope(db.TenantSignInConnections)
                          on new { row.TenantId, row.ConnectionId } equals new { allowed.TenantId, allowed.ConnectionId }
                      where row.ConnectionId == upstream && row.TenantId == connection.TenantId && row.State == SignInConnectionState.Enabled
                          && row.IdentityRevision == identityRevision
                      select row).AnyAsync(cancellationToken);
    }

    /// <summary>Required acr and amr values are honored only when the stored evidence carries them.</summary>
    public static bool EvidenceSatisfies(ClientConnection connection, TenantClientPolicy? policy) =>
        (policy?.RequiredAuthenticationContextClass is not { } acr || string.Equals(connection.AuthenticationContextClass, acr, StringComparison.Ordinal))
        && (policy?.RequiredAuthenticationMethod is not { } amr || connection.AuthenticationMethods.Contains(amr, StringComparer.Ordinal));
}
