using System.Security.Cryptography;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using Corfedo.Identity.ClientConnections;

namespace Corfedo.Identity.ApiKeys;

/// <summary>API-key mutations share the caller's context and transaction and never commit it.</summary>
public static class ApiKeyProvisioning
{
    public static async Task<ApiKeyCreated> CreateAsync(CorfedoDbContext db, IOpenIddictApplicationManager applications,
        IOpenIddictAuthorizationManager authorizations, ApiKeyLimits installation, HostingOptions hosting, AuditLog audit, AuditSource source,
        Guid tenantId, Guid actorId, string label, IReadOnlyList<string> capabilities,
        ResourceKindSelection selection, ApiKeyPublicKey publicKey, DateTimeOffset? expiresAt, IReadOnlyList<string>? networks, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        RequireTransaction(db);

        // PostgreSQL timestamps retain microseconds (10 ticks); the returned expiry equals the stored one.
        expiresAt = expiresAt?.ToUniversalTime() is { } requested ? requested.AddTicks(-(requested.Ticks % 10)) : null;
        now = now.ToUniversalTime();
        ApiKeyRules.Validate(label, capabilities, selection);
        var allowedNetworks = networks is null ? null : NetworkAllowlists.Parse(networks, NetworkAllowlists.MaximumKeyEntries);
        installation.Validate();
        var createdBy = source.ActorId;
        if (tenantId == Guid.Empty || actorId == Guid.Empty || createdBy == Guid.Empty)
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "A tenant, actor and creator are required.");
        }

        var keys = ApiKeyKeys.Parse([publicKey]);

        // The member lock also arbitrates the per-actor key limit.
        var member = await MemberIssuanceLock.AcquireAsync(db, tenantId, actorId, cancellationToken);
        var actor = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .SingleOrDefaultAsync(x => x.ActorId == actorId, cancellationToken);
        if (actor is not { State: ActorState.Active, Kind: ActorKind.User or ActorKind.ServiceAccount } || member is null
            || (actor.Kind == ActorKind.ServiceAccount && !await db.InScope(db.ServiceAccounts)
                .AnyAsync(x => x.TenantId == tenantId && x.ActorId == actorId, cancellationToken)))
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "The actor requires an active membership in this tenant.");
        }

        // The key is issued for the workspace's current host; after a slug change that host stays an accepted alias.
        var origin = hosting.WorkspaceOrigin(await db.InScope(db.Tenants).Where(x => x.TenantId == tenantId)
            .Select(x => x.Slug).SingleAsync(cancellationToken));
        var tenantPolicy = await db.InScope(db.ClientPolicies).AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId, cancellationToken);
        var policy = ApiKeyPolicy.Effective(installation, tenantPolicy, member);
        if (actor.Kind == ActorKind.User && !policy.PersonalKeysEnabled)
        {
            throw new OperationFailure(FailureCode.PermissionDenied, "Personal API keys are disabled for this member.");
        }

        var maximum = actor.Kind == ActorKind.User ? policy.PersonalMaximumLifetime : policy.ServiceMaximumLifetime;
        if ((actor.Kind == ActorKind.User && expiresAt is null) || expiresAt <= now
            || (maximum is { } lifetime && expiresAt > now + lifetime))
        {
            throw new OperationFailure(FailureCode.InvalidArgument,
                "The API-key expiry must be in the future and within the current maximum lifetime.");
        }

        await ConnectionRepositorySelection.RequireAsync(db, tenantId, actorId, capabilities, selection, cancellationToken);
        var active = db.ClientConnectionsInScope().AsNoTracking().Where(x => x.TenantId == tenantId && x.ActorId == actorId
            && x.Kind == ClientConnectionKind.ApiKey && db.ValidAuthorizationIds().Contains(x.AuthorizationId)
            && (x.AbsoluteExpiresAt == null || x.AbsoluteExpiresAt > now));
        if (maximum is { } bound) active = active.Where(x => x.CreatedAt > now - bound);
        if (await active.CountAsync(cancellationToken) >= installation.MaximumActiveKeysPerActor)
        {
            throw new OperationFailure(FailureCode.Conflict, "The maximum number of active API keys has been reached.");
        }

        // The client ID carries 128 random bits.
        var clientId = "ck_" + Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16));
        var applicationDescriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = clientId,
            DisplayName = label,
            ClientType = OpenIddictConstants.ClientTypes.Confidential,
            JsonWebKeySet = keys,
            Requirements = { OpenIddictConstants.Requirements.Prefixes.Feature + "dpop" },
            Permissions = { OpenIddictConstants.Permissions.Endpoints.Token, OpenIddictConstants.Permissions.GrantTypes.ClientCredentials },
        };
        foreach (var capability in capabilities) applicationDescriptor.Permissions.Add(OpenIddictConstants.Permissions.Prefixes.Scope + capability);
        var application = await applications.CreateAsync(applicationDescriptor, cancellationToken);

        var authorizationDescriptor = new OpenIddictAuthorizationDescriptor
        {
            ApplicationId = await applications.GetIdAsync(application, cancellationToken),
            Subject = actorId.ToString("D"),
            Status = OpenIddictConstants.Statuses.Valid,
            Type = OpenIddictConstants.AuthorizationTypes.Permanent,
            CreationDate = now,
        };
        foreach (var capability in capabilities) authorizationDescriptor.Scopes.Add(capability);
        var authorization = await authorizations.CreateAsync(authorizationDescriptor, cancellationToken);

        var connection = new ClientConnection
        {
            ClientConnectionId = Guid.NewGuid(),
            AuthorizationId = Guid.Parse((await authorizations.GetIdAsync(authorization, cancellationToken))!),
            TenantId = tenantId,
            ActorId = actorId,
            ClientId = clientId,
            Resource = WorkspaceResources.Api(origin).AbsoluteUri,
            Kind = ClientConnectionKind.ApiKey,
            Label = label,
            CreatedByActorId = createdBy,
            CapabilityCeiling = capabilities.Order(StringComparer.Ordinal).ToArray(),
            CreatedAt = now,
            AbsoluteExpiresAt = expiresAt,
            AllowedNetworks = allowedNetworks,
            CredentialRevision = member.CredentialRevision,
        };
        db.ClientConnections.Add(connection);
        ConnectionRepositorySelection.Store(db, connection, selection);
        var formattedNetworks = allowedNetworks is null ? null : NetworkAllowlists.Format(allowedNetworks);
        audit.Append(db, source.ForTenant(tenantId), AuditActions.ApiKeyCreated.For(AuditRef.ClientConnection(connection.ClientConnectionId, label),
                new()
                {
                    Scopes = connection.CapabilityCeiling,
                    Repositories = selection.Mode == ResourceSelectionMode.All ? ConnectionRepositories.All : ConnectionRepositories.Selected,
                    SelectedRepositories = selection.Mode == ResourceSelectionMode.All ? null : selection.Ids.Count,
                    ExpiresAt = expiresAt,
                    Networks = formattedNetworks,
                })
            .With(AuditReferenceRole.Owner, AuditRef.Actor(actorId)).WithTime(now));
        ChangeFeed.Record(db, ChangeKind.ClientConnection, tenantId, connection.ClientConnectionId, connection.Revision);
        return new()
        {
            ClientConnectionId = connection.ClientConnectionId,
            ClientId = clientId,
            KeyId = keys.Keys[0].Kid,
            TenantId = tenantId,
            ActorId = actorId,
            ApiBaseUri = origin,
            Label = label,
            Capabilities = connection.CapabilityCeiling,
            ExpiresAt = expiresAt,
            Revision = connection.Revision,
            Networks = formattedNetworks,
        };
    }

    /// <summary>
    /// Replaces the networks a key may be used from, or removes its list for null. The caller has checked who may change the key.
    /// </summary>
    public static async Task<SetApiKeyNetworksResponse> SetNetworksAsync(CorfedoDbContext db, ClientConnectionRevocation revocation,
        Guid clientConnectionId, IReadOnlyList<string>? networks, long expectedRevision, AuditLog audit, AuditSource source, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        RequireTransaction(db);
        var allowedNetworks = networks is null ? null : NetworkAllowlists.Parse(networks, NetworkAllowlists.MaximumKeyEntries);
        var connection = await revocation.LockAsync(clientConnectionId, cancellationToken);
        if (connection is not { Kind: ClientConnectionKind.ApiKey }) throw new OperationFailure(FailureCode.NotFound, "The API key does not exist.");
        if (expectedRevision < 1 || connection.Revision != expectedRevision)
        {
            throw new OperationFailure(FailureCode.RevisionChanged, "The API key changed. Reload before editing it.");
        }

        if (!await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, cancellationToken))
        {
            throw new OperationFailure(FailureCode.Conflict, "A revoked API key cannot be changed.");
        }

        var previous = connection.AllowedNetworks is null ? null : NetworkAllowlists.Format(connection.AllowedNetworks);
        var current = allowedNetworks is null ? null : NetworkAllowlists.Format(allowedNetworks);
        if (previous is null ? current is not null : current is null || !previous.SequenceEqual(current, StringComparer.Ordinal))
        {
            connection.AllowedNetworks = allowedNetworks;
            connection.Revision = checked(connection.Revision + 1);
            ChangeFeed.Record(db, ChangeKind.ClientConnection, connection.TenantId, connection.ClientConnectionId, connection.Revision);
            audit.Append(db, source.ForTenant(connection.TenantId), AuditActions.ApiKeyNetworksChanged
                .For(AuditRef.ClientConnection(connection.ClientConnectionId, connection.Label), new() { From = previous, To = current })
                .With(AuditReferenceRole.Owner, AuditRef.Actor(connection.ActorId)).WithTime(now));
        }

        return new() { ClientConnectionId = connection.ClientConnectionId, Networks = current, Revision = connection.Revision };
    }

    public static async Task<ReplaceApiKeyPublicKeysResponse> ReplaceKeysAsync(CorfedoDbContext db, IOpenIddictApplicationManager applications,
        ClientConnectionRevocation revocation, Guid clientConnectionId, IReadOnlyList<string> retainKeyIds,
        IReadOnlyList<ApiKeyPublicKey> addPublicKeys, long expectedRevision, AuditLog audit, AuditSource source, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        RequireTransaction(db);
        // An API key holds one or two public keys after the replacement.
        if (retainKeyIds is null || addPublicKeys is null || retainKeyIds.Count + addPublicKeys.Count is < 1 or > 2
            || retainKeyIds.Any(string.IsNullOrWhiteSpace) || retainKeyIds.Distinct(StringComparer.Ordinal).Count() != retainKeyIds.Count)
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "Retain and add 1–2 distinct keys.");
        }

        var connection = await revocation.LockAsync(clientConnectionId, cancellationToken);
        if (connection is not { Kind: ClientConnectionKind.ApiKey }) throw new OperationFailure(FailureCode.NotFound, "The API key does not exist.");
        if (expectedRevision < 1 || connection.Revision != expectedRevision)
        {
            throw new OperationFailure(FailureCode.RevisionChanged, "The API key changed. Reload before editing it.");
        }

        if (!await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, cancellationToken))
        {
            throw new OperationFailure(FailureCode.Conflict, "A revoked API key cannot be rotated.");
        }

        var application = await ApplicationAsync(db, connection, cancellationToken);
        var descriptor = new OpenIddictApplicationDescriptor();
        await applications.PopulateAsync(descriptor, application, cancellationToken);
        var registered = descriptor.JsonWebKeySet?.Keys ?? [];
        if (retainKeyIds.Any(id => !registered.Any(key => key.Kid == id)))
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "Every retained key ID must be registered on this API key.");
        }

        var added = addPublicKeys.Count == 0 ? [] : ApiKeyKeys.Parse(addPublicKeys).Keys;
        if (added.Any(key => registered.Any(current => current.Kid == key.Kid)))
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "An added key must not already be registered.");
        }

        var retained = retainKeyIds.Select(id => registered.Single(key => key.Kid == id));
        var keys = ApiKeyKeys.Parse(retained.Concat(added).Select(key => new ApiKeyPublicKey
        {
            Kty = key.Kty,
            Crv = key.Crv,
            X = key.X,
            Y = key.Y,
        }).ToArray());
        descriptor.JsonWebKeySet = keys;
        await applications.UpdateAsync(application, descriptor, cancellationToken);

        connection.Revision = checked(connection.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.ClientConnection, connection.TenantId, connection.ClientConnectionId, connection.Revision);
        audit.Append(db, source.ForTenant(connection.TenantId), AuditActions.ApiKeyKeysChanged
            .For(AuditRef.ClientConnection(connection.ClientConnectionId, connection.Label))
            .With(AuditReferenceRole.Owner, AuditRef.Actor(connection.ActorId))
            .WithTime(now));
        return new()
        {
            ClientConnectionId = connection.ClientConnectionId,
            KeyIds = keys.Keys.Select(x => x.Kid).ToArray(),
            Revision = connection.Revision,
        };
    }

    public static async Task<bool> RevokeLockedAsync(CorfedoDbContext db, IOpenIddictApplicationManager applications,
        ClientConnectionRevocation revocation, ClientConnection connection, AuditSource source, ConnectionRevocationCause cause,
        CancellationToken cancellationToken)
    {
        RequireTransaction(db);
        if (connection.Kind != ClientConnectionKind.ApiKey) throw new OperationFailure(FailureCode.InvalidArgument, "An API key is required.");
        var revoked = await revocation.RevokeLockedAsync(connection, source, cause, cancellationToken);
        if (!revoked) return false;

        var application = await ApplicationAsync(db, connection, cancellationToken);
        var descriptor = new OpenIddictApplicationDescriptor();
        await applications.PopulateAsync(descriptor, application, cancellationToken);
        descriptor.Permissions.RemoveWhere(x => x.StartsWith(OpenIddictConstants.Permissions.Prefixes.Endpoint, StringComparison.Ordinal)
            || x.StartsWith(OpenIddictConstants.Permissions.Prefixes.GrantType, StringComparison.Ordinal));
        await applications.UpdateAsync(application, descriptor, cancellationToken);
        return true;
    }

    /// <summary>
    /// Revokes only this actor's API keys in this tenant and returns how many were revoked. The caller owns the transaction and tenant access
    /// lock.
    /// </summary>
    public static async Task<int> RevokeActorKeysAsync(CorfedoDbContext db, IOpenIddictApplicationManager applications,
        ClientConnectionRevocation revocation, Guid tenantId, Guid actorId, AuditSource source, ConnectionRevocationCause cause,
        CancellationToken cancellationToken)
    {
        RequireTransaction(db);
        var connections = await db.ClientConnectionsInScope().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ActorId == actorId && x.Kind == ClientConnectionKind.ApiKey)
            .OrderBy(x => x.AuthorizationId).Select(x => x.ClientConnectionId).ToArrayAsync(cancellationToken);
        var revoked = 0;
        foreach (var id in connections)
        {
            if (await revocation.LockAsync(id, cancellationToken) is { } connection
                && await RevokeLockedAsync(db, applications, revocation, connection, source, cause, cancellationToken))
            {
                revoked++;
            }
        }

        return revoked;
    }

    private static Task<OpenIddictEntityFrameworkCoreApplication<Guid>> ApplicationAsync(CorfedoDbContext db,
        ClientConnection connection, CancellationToken cancellationToken) =>
        db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess])
            .SingleAsync(x => x.ClientId == connection.ClientId
                && x.Authorizations.Any(a => a.Id == connection.AuthorizationId), cancellationToken);

    private static void RequireTransaction(CorfedoDbContext db)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("API-key mutation requires the caller's transaction.");
    }
}
