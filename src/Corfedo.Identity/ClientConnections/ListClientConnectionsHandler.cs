using Corfedo.Runtime.Execution;
using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.ApiKeys;
using Corfedo.Runtime.Paging;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Identity.ClientConnections;

public sealed class ListClientConnectionsHandler(CorfedoDbContext db, IApplicationAccess authorization, OperationAccess operation, ICurrentActor caller,
    ApiKeyLimits installation, IOpenIddictApplicationManager applications, TimeProvider time)
    : IOperationHandler<ListClientConnectionsRequest, ListClientConnectionsResponse>
{
    private const string Listing = "client-connections";

    public async ValueTask<ListClientConnectionsResponse> Handle(ListClientConnectionsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var access = operation.Tenant;
        if (request.Scope == ClientConnectionScope.Tenant && (access.Permissions & TenantPermissions.ClientApplicationsRead) == 0)
        {
            var serviceAccount = request.Kind == ClientConnectionType.ApiKey && request.ActorId is { } target
                && (access.Permissions & TenantPermissions.ServiceAccountsRead) != 0
                && await (from profile in db.ServiceAccounts.AsNoTracking()
                    join actor in db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking() on profile.ActorId equals actor.ActorId
                    where profile.ActorId == target && actor.Kind == ActorKind.ServiceAccount
                    select profile.ActorId).AnyAsync(cancellationToken);
            if (!serviceAccount) await authorization.RequireTenantAsync(TenantPermissions.ClientApplicationsRead, cancellationToken);
        }

        // The cursor binds the filters: another selection lists other connections.
        var scope = $"{request.Scope}:{request.Kind}:{request.ActorId}";
        var after = KeysetPosition<Guid>.ReadUnkeyed(request.Cursor, Listing, scope);
        var valid = db.ValidAuthorizationIds();
        var kind = request.Kind is { } filter ? (ClientConnectionKind?)(int)filter : null;
        var rows = await (from connection in db.ClientConnections.AsNoTracking()
            join actor in db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking() on connection.ActorId equals actor.ActorId
            where (request.Scope == ClientConnectionScope.Tenant || connection.ActorId == caller.ActorId)
                && (kind == null || connection.Kind == kind)
                && (request.ActorId == null || connection.ActorId == request.ActorId)
                && (after == null || connection.ClientConnectionId.CompareTo(after.Id) > 0)
            orderby connection.ClientConnectionId
            select new { Connection = connection, ActorKind = actor.Kind, Valid = valid.Contains(connection.AuthorizationId),
                SelectionCount = db.ClientConnectionRepositories.Count(x => x.ClientConnectionId == connection.ClientConnectionId) })
            .Take(request.Limit + 1).ToListAsync(cancellationToken);
        var authorizationIds = rows.Take(request.Limit).Where(x => x.Connection.Kind == ClientConnectionKind.ApiKey)
            .Select(x => x.Connection.AuthorizationId).ToArray();
        var keyApplications = await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>()
            .IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => x.Authorizations.Any(a => authorizationIds.Contains(a.Id)))
            .ToDictionaryAsync(x => x.ClientId!, cancellationToken);
        var clientIds = rows.Take(request.Limit).Where(x => x.Connection.Kind == ClientConnectionKind.Interactive)
            .Select(x => x.Connection.ClientId).Distinct().ToArray();
        var clientNames = await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>()
            .IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => clientIds.Contains(x.ClientId!))
            .ToDictionaryAsync(x => x.ClientId!, x => x.DisplayName, cancellationToken);
        var policy = await db.ClientPolicies.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var effective = ApiKeyPolicy.Effective(installation, policy, null);
        var now = time.GetUtcNow();
        var page = new List<ClientConnectionSummary>();
        foreach (var row in rows.Take(request.Limit))
        {
            IReadOnlyList<string> keyIds = [];
            if (row.Connection.Kind == ClientConnectionKind.ApiKey
                && keyApplications.TryGetValue(row.Connection.ClientId, out var application))
                keyIds = Array.AsReadOnly((await applications.GetJsonWebKeySetAsync(application, cancellationToken))?.Keys
                    .Select(x => x.Kid).Order(StringComparer.Ordinal).ToArray() ?? []);
            DateTimeOffset? expires;
            if (row.Connection.Kind == ClientConnectionKind.ApiKey)
            {
                var maximum = row.ActorKind == ActorKind.User ? effective.PersonalMaximumLifetime : effective.ServiceMaximumLifetime;
                expires = new[] { row.Connection.AbsoluteExpiresAt, maximum is { } lifetime ? row.Connection.CreatedAt + lifetime : (DateTimeOffset?)null }.Min();
            }
            else expires = new[] { row.Connection.AbsoluteExpiresAt, row.Connection.AuthenticationExpiresAt, row.Connection.InactivityExpiresAt }.Min();
            page.Add(new()
            {
                ClientConnectionId = row.Connection.ClientConnectionId, ActorId = row.Connection.ActorId, ClientId = row.Connection.ClientId,
                Resource = row.Connection.Resource, Kind = (ClientConnectionType)row.Connection.Kind, ActorKind = row.ActorKind switch
                { ActorKind.User => ClientConnectionActorKind.User, ActorKind.ServiceAccount => ClientConnectionActorKind.ServiceAccount,
                    _ => throw new InvalidOperationException("A connection requires a User or ServiceAccount actor.") },
                Label = row.Connection.Label, KeyIds = keyIds, CreatedByActorId = row.Connection.CreatedByActorId,
                RepositorySelection = new() { Mode = (ResourceSelectionMode)row.Connection.RepositorySelection, Count = row.SelectionCount },
                Capabilities = row.Connection.CapabilityCeiling.Where(ClientScopes.IsKnown).ToArray().AsReadOnly(),
                Status = !row.Valid ? ClientConnectionStatus.Revoked : expires is { } end && end <= now ? ClientConnectionStatus.Expired : ClientConnectionStatus.Active,
                CreatedAt = row.Connection.CreatedAt, ExpiresAt = expires, LastUsedAt = row.Connection.LastUsedAt, Revision = row.Connection.Revision,
                ClientName = row.Connection.Kind == ClientConnectionKind.Interactive
                    ? ClientCatalogue.DisplayName(row.Connection.ClientId, clientNames.GetValueOrDefault(row.Connection.ClientId))
                    : null,
                Networks = row.Connection.AllowedNetworks is { } networks ? NetworkAllowlists.Format(networks) : null
            });
        }

        await transaction.CommitAsync(cancellationToken);
        return new()
        {
            Connections = page.AsReadOnly(),
            NextCursor = rows.Count > request.Limit ? KeysetPosition<Guid>.WriteUnkeyed(page[^1].ClientConnectionId, Listing, scope) : null,
        };
    }
}
