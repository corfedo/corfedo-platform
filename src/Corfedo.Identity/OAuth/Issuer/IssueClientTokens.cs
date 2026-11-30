using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.ClientConnections;
using Corfedo.Identity.NetworkPolicies;
using Corfedo.Identity.OAuth.Validation;
using System.Security.Claims;
using Corfedo.Contracts.Hosting;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Contracts.Identity;
using Corfedo.Identity.OAuth.ClientMetadata;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server;
using Microsoft.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Corfedo.Identity.OAuth.Issuer;

/// <summary>
/// Turns a valid bound grant into the framework sign-in principal. Code exchange and refresh re-evaluate the connection's
/// current authority under the parent lock; client credentials use the API key's single provisioned grant.
/// Nothing is created here: no synthetic subject, default tenant or opportunistic grant.
/// </summary>
internal sealed class IssueClientTokens(OAuthRequestTransaction transaction, IOpenIddictApplicationManager applications,
    IOpenIddictAuthorizationManager authorizations, OAuthSettings options, ApiKeyLimits apiKeys, TimeProvider time, NetworkAccessDenials denials,
    IOAuthPipelineObserver? observer = null) : IOpenIddictServerHandler<HandleTokenRequestContext>
{
    public async ValueTask HandleAsync(HandleTokenRequestContext context)
    {
        if (context.Request.IsClientCredentialsGrantType()) await ApiKeyAsync(context);
        else if (context.Request.IsRefreshTokenGrantType()) await InteractiveAsync(context, context.RefreshTokenPrincipal!);
        else if (context.Request.IsAuthorizationCodeGrantType()) await InteractiveAsync(context, context.AuthorizationCodePrincipal!);
    }

    private async Task ApiKeyAsync(HandleTokenRequestContext context)
    {
        var proof = context.Transaction.GetProperty<DpopProof.Validated>(DpopTokenEndpoint.ProofProperty);
        if (proof is null)
        {
            context.Reject("invalid_dpop_proof");
            return;
        }

        var application = await applications.FindByClientIdAsync(context.ClientId!, context.CancellationToken);
        if (application is null)
        {
            context.Reject(Errors.InvalidClient);
            return;
        }

        var applicationId = Guid.Parse((await applications.GetIdAsync(application, context.CancellationToken))!);
        await transaction.BeginAsync(context.CancellationToken);
        await transaction.LimitLockWaitAsync(context.CancellationToken);
        // Re-evaluated after a concurrent revocation commits, so a waiting issuer sees the revoked status. More than one
        // provisioned grant is ambiguous and fails closed.
        if (observer is not null) await observer.BeforeLockAsync();
        // The key's workspace and actor select the member locks, taken before the authorization's.
        var owners = await transaction.Db.ClientConnectionsInScope().AsNoTracking()
            .Where(x => x.ClientId == context.ClientId && x.Kind == ClientConnectionKind.ApiKey).Select(x => new { x.TenantId, x.ActorId })
            .Distinct().ToListAsync(context.CancellationToken);
        if (owners is not [var owner] || await MemberIssuanceLock.AcquireAsync(transaction.Db, owner.TenantId, owner.ActorId, context.CancellationToken) is null)
        {
            context.Reject(Errors.UnauthorizedClient);
            return;
        }
        var grants = await transaction.Db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().FromSqlInterpolated($"""
            SELECT a.* FROM oauth.authorizations a WHERE a."ApplicationId" = {applicationId} AND a."Type" = {AuthorizationTypes.Permanent}
              AND a."Status" = {Statuses.Valid} AND EXISTS (SELECT 1 FROM oauth.client_connections c WHERE c."AuthorizationId" = a."Id"
              AND c."ClientId" = {context.ClientId} AND c."Kind" = {(int)ClientConnectionKind.ApiKey}) FOR UPDATE OF a
            """).AsNoTracking().ToListAsync(context.CancellationToken);
        if (observer is not null) await observer.AfterLockAsync();
        if (grants.Count != 1)
        {
            context.Reject(Errors.UnauthorizedClient);
            return;
        }

        var now = time.GetUtcNow();
        var connection = await transaction.Db.ClientConnectionsInScope().SingleOrDefaultAsync(x => x.AuthorizationId == grants[0].Id, context.CancellationToken);
        var state = connection is null ? null : await ClientConnectionAuthority.EvaluateAsync(transaction.Db, connection, options.Human, apiKeys, now, context.CancellationToken);
        var host = WorkspaceIssuer.Host(context.Transaction);
        if (state is not { IsCurrent: true, Kind: ClientConnectionKind.ApiKey } || state.ClientId != context.ClientId || host is null
            || connection!.TenantId != host.Tenant)
        {
            context.Reject(Errors.UnauthorizedClient);
            return;
        }

        if (await NetworkDenialAsync(context, connection) is { } denied)
        {
            context.Reject(Errors.UnauthorizedClient, denied);
            return;
        }

        var requested = context.Request.GetScopes().ToArray();
        var granted = requested.Length == 0 ? state.Capabilities.ToArray() : requested;
        if (granted.Any(x => !state.Capabilities.Contains(x, StringComparer.Ordinal)) || granted.Contains(Scopes.OfflineAccess))
        {
            context.Reject(Errors.InvalidScope);
            return;
        }
        connection.LastUsedAt = now;
        connection.Revision = checked(connection.Revision + 1);
        ChangeFeed.Record(transaction.Db, ChangeKind.ClientConnection, connection.TenantId, connection.ClientConnectionId, connection.Revision);
        var principal = new ClaimsPrincipal(new ClaimsIdentity("Corfedo", Claims.Name, Claims.Role));
        principal.SetClaim(Claims.Subject, state.ActorId.ToString("D")).SetScopes(granted).SetResources(WorkspaceResources.Api(host.Origin).AbsoluteUri)
            .SetAuthorizationId(state.AuthorizationId.ToString("D"));
        principal.SetAccessTokenLifetime(Shortest(options.AccessTokenLifetime, state.ExpiresAt));
        DpopBinding.Set(principal, proof.Jkt);
        principal.SetDestinations(_ => [Destinations.AccessToken]);
        context.SignIn(principal);
    }

    private async Task InteractiveAsync(HandleTokenRequestContext context, ClaimsPrincipal presented)
    {
        var now = time.GetUtcNow();
        if (!Guid.TryParse(presented.GetAuthorizationId(), out var authorization))
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }
        var db = transaction.Db;
        var connection = await db.ClientConnectionsInScope().SingleOrDefaultAsync(x => x.AuthorizationId == authorization, context.CancellationToken);
        var state = connection is null ? null : await ClientConnectionAuthority.EvaluateAsync(db, connection, options.Human, apiKeys, now, context.CancellationToken);
        // Codes and refresh tokens are redeemed only on a host of their connection's workspace, and the issued token names the
        // same kind of resource on this host.
        var host = WorkspaceIssuer.Host(context.Transaction);
        var resource = host is null || connection is null ? null : WorkspaceResources.Equivalent(connection.Resource, host.Origin);
        if (state is not { IsCurrent: true, Kind: ClientConnectionKind.Interactive } || state.ClientId != context.ClientId || resource is null
            || connection!.TenantId != host!.Tenant || context.Request.GetResources() is { Length: > 0 } named && !named.SequenceEqual([resource.AbsoluteUri]))
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }
        if (await NetworkDenialAsync(context, connection) is { } denied)
        {
            context.Reject(Errors.InvalidGrant, denied);
            return;
        }
        // A metadata document client's grant is bound to the security profile it was authorized under; a grant without one fails closed.
        ClientSecurityProfile? pinned = null;
        if (ClientIdentifiers.IsClientIdUrl(context.ClientId))
        {
            pinned = await ClientSecurityProfile.PinnedAsync(authorizations, authorization, context.CancellationToken);
            if (pinned is null || await applications.FindByClientIdAsync(context.ClientId!, context.CancellationToken) is not { } application
                || !pinned.Admits(await ClientSecurityProfile.CurrentAsync(applications, application, context.CancellationToken)))
            {
                context.Reject(Errors.InvalidGrant);
                return;
            }
        }
        var proof = context.Transaction.GetProperty<DpopProof.Validated>(DpopTokenEndpoint.ProofProperty);
        if (context.Request.IsRefreshTokenGrantType())
        {
            if (connection!.DpopJkt is { } binding ? proof?.Jkt != binding : proof is not null)
            {
                context.Reject("invalid_dpop_proof");
                return;
            }
        }
        else
        {
            // A code issued while the client required DPoP needs a proof even after the document drops the requirement.
            if (connection!.DpopJkt is { } binding && proof?.Jkt != binding || pinned is { Dpop: true } && proof is null)
            {
                context.Reject("invalid_dpop_proof");
                return;
            }
            connection.DpopJkt = proof?.Jkt;
        }
        var original = presented.GetScopes().ToArray();
        var requested = context.Request.GetScopes().ToArray();
        if (requested.Any(x => !original.Contains(x, StringComparer.Ordinal)))
        {
            context.Reject(Errors.InvalidScope);
            return;
        }
        // Narrowing is allowed; the current ceiling (approval included) always applies and offline_access stays with the grant.
        var wanted = (requested.Length == 0 ? original : requested.Concat(original.Where(x => x == Scopes.OfflineAccess))).Distinct().ToArray();
        var granted = wanted.Where(x => state.Capabilities.Contains(x, StringComparer.Ordinal)).ToArray();
        if (granted.Length == 0 || !granted.Any(x => x != Scopes.OfflineAccess))
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }

        // Authoritative activity: redemption of an authorization code or refresh token renews inactivity, nothing else.
        var (_, _, inactivity) = options.Human.Effective(await db.AcrossTenants(db.ClientPolicies)
            .AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == connection!.TenantId, context.CancellationToken));
        connection!.InactivityExpiresAt = now + inactivity;
        connection.LastUsedAt = now;
        connection.Revision = checked(connection.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.ClientConnection, connection.TenantId, connection.ClientConnectionId, connection.Revision);
        var renewed = await ClientConnectionAuthority.EvaluateAsync(db, connection, options.Human, apiKeys, now, context.CancellationToken);
        if (!renewed.IsCurrent)
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }

        presented.SetScopes(granted).SetResources(resource.AbsoluteUri);
        presented.SetAccessTokenLifetime(Shortest(options.AccessTokenLifetime, renewed.ExpiresAt));
        presented.SetRefreshTokenLifetime(Shortest(TimeSpan.MaxValue, renewed.ExpiresAt));
        if (connection.DpopJkt is { } jkt) DpopBinding.Set(presented, jkt);
        presented.SetDestinations(_ => [Destinations.AccessToken]);
        context.SignIn(presented);
    }

    // The workspace's and the API key's network allowlists, read in the request's transaction, against the token request's address.
    private async Task<string?> NetworkDenialAsync(HandleTokenRequestContext context, ClientConnection connection)
    {
        var networks = await transaction.Db.AcrossTenants(transaction.Db.NetworkPolicies).AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId).Select(x => x.AllowedNetworks).SingleOrDefaultAsync(context.CancellationToken);
        var workspace = networks is null ? TenantNetworkAccess.Unrestricted : new() { Workspace = new(networks) };
        return denials.Check(workspace, connection.AllowedNetworks is { } key ? new(key) : null,
            context.Transaction.GetHttpRequest()?.HttpContext.Connection.RemoteIpAddress, "token", connection.TenantId, connection.ClientConnectionId);
    }

    private TimeSpan Shortest(TimeSpan lifetime, DateTimeOffset deadline)
    {
        var remaining = deadline - time.GetUtcNow();
        return remaining < lifetime ? (remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1)) : lifetime;
    }
}
