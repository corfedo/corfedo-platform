using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using Corfedo.Identity.ApiKeys;

namespace Corfedo.Identity.ClientConnections;

/// <summary>
/// Revokes exactly one independent connection through the framework managers: the authorization, every credential issued
/// under it, the connection revision, audit and change feed. It runs inside the caller's operation transaction and context
/// and never commits: the caller checks authorization, calls <see cref="LockAsync"/> before loading anything it will track,
/// then saves and commits once. Issuance and refresh take the same parent lock first.
/// </summary>
public sealed class ClientConnectionRevocation(CorfedoDbContext db, IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens,
    IOpenIddictApplicationManager applications, AuditLog audit)
{
    /// <summary>Locks the connection's framework authorization, then loads the tracked connection. Null when it is not visible to this
    /// scope.</summary>
    public async Task<ClientConnection?> LockAsync(Guid clientConnectionId, CancellationToken cancellationToken)
    {
        var authorizationId = await db.ClientConnectionsInScope().AsNoTracking().Where(x => x.ClientConnectionId == clientConnectionId)
            .Select(x => (Guid?)x.AuthorizationId).SingleOrDefaultAsync(cancellationToken);
        if (authorizationId is null) return null;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('lock_timeout', '10000ms', true)", cancellationToken);
        await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>()
            .FromSqlInterpolated($"SELECT * FROM oauth.authorizations WHERE \"Id\" = {authorizationId} FOR UPDATE")
            .IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking().ToListAsync(cancellationToken);
        return await db.ClientConnectionsInScope().Where(x => x.ClientConnectionId == clientConnectionId).SingleAsync(cancellationToken);
    }

    /// <summary>
    /// Revokes the locked connection, audited with the given source and cause and the connection's owner; an interactive connection is labelled
    /// with its app's name and references the app. Returns false when it was already revoked (nothing changes).
    /// </summary>
    public async Task<bool> RevokeLockedAsync(ClientConnection connection, AuditSource source, ConnectionRevocationCause cause, CancellationToken cancellationToken)
    {
        var authorization = await authorizations.FindByIdAsync(connection.AuthorizationId.ToString("D"), cancellationToken);
        if (authorization is null || !await authorizations.HasStatusAsync(authorization, OpenIddictConstants.Statuses.Valid, cancellationToken)) return false;
        // False here includes a failed write validation; it is never reported as a successful revocation.
        if (!await authorizations.TryRevokeAsync(authorization, cancellationToken)) throw new OperationFailure(FailureCode.Unavailable, "The authorization could not be revoked.");
        await tokens.RevokeByAuthorizationIdAsync(connection.AuthorizationId.ToString("D"), cancellationToken);
        await RecordAsync(connection, authorization, source, cause, cancellationToken);
        return true;
    }

    /// <summary>
    /// Records the revocation of a locked connection whose authorization and credentials the framework already revoked in this transaction:
    /// the connection revision, change feed and audit, as <see cref="RevokeLockedAsync"/> records them, without revoking again.
    /// </summary>
    public async Task RecordRevokedLockedAsync(ClientConnection connection, AuditSource source, ConnectionRevocationCause cause, CancellationToken cancellationToken)
    {
        var authorization = await authorizations.FindByIdAsync(connection.AuthorizationId.ToString("D"), cancellationToken)
            ?? throw new InvalidOperationException("The revoked authorization is missing.");
        await RecordAsync(connection, authorization, source, cause, cancellationToken);
    }

    private async Task RecordAsync(ClientConnection connection, object authorization, AuditSource source, ConnectionRevocationCause cause,
        CancellationToken cancellationToken)
    {
        connection.Revision = checked(connection.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.ClientConnection, connection.TenantId, connection.ClientConnectionId, connection.Revision);
        var interactive = connection.Kind == ClientConnectionKind.Interactive;
        var clientName = interactive ? await ClientNameAsync(connection, authorization, cancellationToken) : null;
        var entry = (cause == ConnectionRevocationCause.Replay ? AuditActions.ConnectionReplayRevoked : AuditActions.ConnectionRevoked)
            .For(AuditRef.ClientConnection(connection.ClientConnectionId, interactive ? clientName : connection.Label), new() { Cause = cause })
            .With(AuditReferenceRole.Owner, AuditRef.Actor(connection.ActorId));
        audit.Append(db, source.ForTenant(connection.TenantId), interactive ? entry.With(AuditReferenceRole.Client, AuditRef.Client(connection.ClientId, clientName)) : entry);
    }

    /// <summary>
    /// The app's name from data already loaded: the framework's authorization lookup includes its application. The application is loaded only
    /// when an authorization this context already tracked lacks it.
    /// </summary>
    private async Task<string> ClientNameAsync(ClientConnection connection, object authorization, CancellationToken cancellationToken)
    {
        if (ClientCatalogue.FindByClientId(connection.ClientId) is { } entry) return entry.DisplayName;
        var row = (OpenIddictEntityFrameworkCoreAuthorization<Guid>)authorization;
        if (row.Application is null) await authorizations.GetApplicationIdAsync(authorization, cancellationToken);
        return ClientCatalogue.DisplayName(connection.ClientId, row.Application?.DisplayName) ?? connection.ClientId;
    }

    /// <summary>Operator and maintenance entry point: one transaction, no caller authorization beyond trusted scope.</summary>
    public async Task<bool> RevokeAsync(Guid clientConnectionId, AuditSource source, ConnectionRevocationCause cause, long? expectedRevision,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var connection = await LockAsync(clientConnectionId, cancellationToken);
        if (connection is not null && expectedRevision is { } expected && connection.Revision != expected)
            throw new OperationFailure(FailureCode.RevisionChanged, "The connection changed. Read its status and retry.");
        if (connection is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        var revoked = connection.Kind == ClientConnectionKind.ApiKey
            ? await ApiKeyProvisioning.RevokeLockedAsync(db, applications, this, connection, source, cause, cancellationToken)
            : await RevokeLockedAsync(connection, source, cause, cancellationToken);
        if (!revoked)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
