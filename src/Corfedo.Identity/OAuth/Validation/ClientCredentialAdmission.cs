using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.Admission;
using Corfedo.Identity.ClientConnections;
using Corfedo.Identity.NetworkPolicies;
using Corfedo.Runtime.Snapshots;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Identity.OAuth.Issuer;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Identity.OAuth.Validation;

/// <summary>
/// Adapts framework-validated authentication and sender binding to trusted authority for one receiving surface: a unary authority, and the
/// <see cref="Corfedo.Contracts.Identity.ClientStreamAdmission"/> of long-lived requests.
/// </summary>
/// <remarks>
/// Connection state comes from the in-memory snapshot store of <see cref="ClientConnectionSource"/>. Actor, membership and tenant state are not
/// evaluated here; the Gateway checks them for every product operation.
/// </remarks>
public sealed class ClientCredentialAdmission(SnapshotStore<Guid, StoredClientConnection> connections, OAuthSettings options,
    ApiKeyLimits apiKeys, TimeProvider time, InvocationLifetimeOptions lifetime,
    DpopAdmission dpop, WorkspaceHosts hosts, SnapshotStore<Guid, TenantNetworkAccess> networks, NetworkAccessDenials denials) : IChannelAdmission
{
    public async Task<InvocationAuthority> AdmitAsync(HttpContext context, InvocationChannel channel)
    {
        if (channel is not (InvocationChannel.Api or InvocationChannel.Mcp)) throw new InvalidOperationException("Public admission requires an API or MCP surface.");
        // Token validation has already bound the issuer and the single audience to this workspace's hosts and this channel.
        var host = context.Features.Get<RequestHost>() is { IsWorkspace: true } workspace ? workspace : null;
        var authentication = await context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        var principal = authentication.Principal;
        if (!authentication.Succeeded || principal is null || host is null
            || principal.GetAudiences() is not [var audience]
            || hosts.OriginSet(host.Tenant)?.Resources(channel).Contains(audience) != true
            || !Guid.TryParse(principal.GetAuthorizationId(), out var authorization)
            || !Guid.TryParse(principal.GetTokenId(), out _)
            || !Guid.TryParse(principal.GetClaim(Claims.Subject), out var actor)
            || principal.GetCreationDate() is null || principal.GetExpirationDate() is not { } expires
            || principal.GetPresenters() is not { Length: 1 } presenters || expires <= time.GetUtcNow())
            throw DpopAdmission.InvalidToken(context, principal);
        var stored = await connections.GetAsync(authorization, context.RequestAborted);
        var connection = stored?.Inputs.Connection;
        // A revoked framework authorization revokes every token issued under it.
        // The connection belongs to this workspace and was authorized for this channel on one of its hosts.
        if (connection is null || !stored!.Inputs.ProtocolValid || connection.TenantId != host.Tenant
            || connection.ActorId != actor || connection.ClientId != presenters[0] || stored.Inputs.Channel != channel)
            throw DpopAdmission.InvalidToken(context, principal);
        await dpop.ValidateAsync(context, principal, connection, host.Origin);
        var state = ClientConnectionAuthority.Evaluate(stored.Inputs, options.Human, apiKeys, time.GetUtcNow(), productAccess: false);
        if (!state.IsCurrent) throw new OperationFailure(FailureCode.PermissionDenied, "Current client connection access is required.");
        var origin = context.RequestOrigin();
        denials.Require(await WorkspaceNetworksAsync(connection.TenantId, context.RequestAborted), stored.KeyNetworks, origin.NetworkAddress,
            Surface(channel), connection.TenantId, connection.ClientConnectionId);
        var caller = new InvocationAuthority
        {
            Selection = stored.Selection, ContinuityId = connection.ClientConnectionId,
            Permissions = OAuthPermissionMapping.Map(principal.GetScopes().Intersect(state.Capabilities, StringComparer.Ordinal)),
            ValidUntil = lifetime.UnaryDeadline(time.GetUtcNow(), state.ExpiresAt < expires ? state.ExpiresAt : expires),
            ActorId = actor, TenantId = connection.TenantId,
            Provenance = new()
            {
                Channel = channel, Origin = channel, CredentialReference = connection.ClientConnectionId, CorrelationId = origin.CorrelationId,
                UserAgent = origin.UserAgent, NetworkAddress = origin.NetworkAddress?.ToString()
            }
        };
        context.Features.Set(new Corfedo.Contracts.Identity.ClientAdmissionInfo
        {
            ClientConnectionId = connection.ClientConnectionId, ClientId = connection.ClientId, Resource = connection.Resource,
            Kind = connection.Kind == Data.Entities.OAuth.ClientConnectionKind.ApiKey ? "apiKey" : "interactive",
            ActorKind = state.ActorKind == Data.Entities.Identity.ActorKind.User ? "user" : "serviceAccount",
            Label = connection.Label, DpopBound = DpopBinding.TryRead(principal, out var jkt) && jkt is not null,
            ExpiresAt = state.ExpiresAt < expires ? state.ExpiresAt : expires
        });
        context.Features.Set(new Corfedo.Contracts.Identity.ClientStreamAdmission
        {
            Authority = caller with { ValidUntil = lifetime.StreamDeadline(time.GetUtcNow(), state.ExpiresAt < expires ? state.ExpiresAt : expires) },
            CurrentAsync = cancellationToken => CurrentAsync(authorization, caller, origin.NetworkAddress, Surface(channel), cancellationToken)
        });
        caller.Validate();
        return caller;
    }

    // The connection is still the request's: the same protocol state, workspace and actor, and current. A request address the network
    // allowlists no longer admit ends the stream with NetworkNotAllowed. The Gateway checks membership and permissions on each operation.
    private async Task<bool> CurrentAsync(Guid authorization, InvocationAuthority admitted, System.Net.IPAddress? address, string surface,
        CancellationToken cancellationToken)
    {
        var stored = await connections.GetAsync(authorization, cancellationToken);
        if (stored?.Inputs.Connection is not { } connection || !stored.Inputs.ProtocolValid || connection.ClientConnectionId != admitted.ContinuityId
            || connection.TenantId != admitted.TenantId || connection.ActorId != admitted.ActorId
            || !ClientConnectionAuthority.Evaluate(stored.Inputs, options.Human, apiKeys, time.GetUtcNow(), productAccess: false).IsCurrent)
            return false;
        denials.Require(await WorkspaceNetworksAsync(connection.TenantId, cancellationToken), stored.KeyNetworks, address, surface, connection.TenantId,
            connection.ClientConnectionId);
        return true;
    }

    private static string Surface(InvocationChannel channel) => channel == InvocationChannel.Api ? "api" : "mcp";

    // An existing tenant always loads a value; a missing one fails closed.
    private async Task<TenantNetworkAccess> WorkspaceNetworksAsync(Guid tenant, CancellationToken cancellationToken) =>
        await networks.GetAsync(tenant, cancellationToken) ?? throw new OperationFailure(FailureCode.Unavailable, "The workspace's network access is unavailable.");

}
