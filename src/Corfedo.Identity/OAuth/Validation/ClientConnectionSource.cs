using System.Collections.Frozen;
using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Identity.ClientConnections;
using Corfedo.Identity.NetworkPolicies;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.OAuth.Validation;

/// <summary>
/// One connection's admission state: the rows its authority derives from and its repository selection, read together, and an API key's
/// network allowlist as matched at admission.
/// </summary>
public sealed record StoredClientConnection
{
    public required ClientConnectionInputs Inputs { get; init; }
    public required ResourceSelection Selection { get; init; }
    public NetworkAllowList? KeyNetworks { get; init; }
}

/// <summary>
/// Loads OAuth connection admission state for the API and MCP channels, keyed by authorization ID. A value depends on its
/// connection, its actor's membership and groups, its tenant's access and client policy and, for an interactive connection, the state, identity
/// revision and allowed-set membership of the sign-in connection it was created through. A sign-in connection change drops every value.
/// </summary>
public sealed class ClientConnectionSource(DbContextOptions<CorfedoDbContext> database) : ISnapshotSource<Guid, StoredClientConnection>
{
    // Entities, strings and bookkeeping of one connection; the default store budget holds about 100,000 connections.
    private const long ConnectionBytes = 2048;

    public static string Name => "ClientConnection";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.ClientConnection, ChangeKind.MemberAccess, ChangeKind.TenantAccess,
        ChangeKind.ConnectionConfiguration);

    public Task<StoredClientConnection?> LoadAsync(Guid authorizationId, long maximumBytes, CancellationToken cancellationToken) =>
        ReadAsync(authorizationId, cancellationToken);

    public long Size(StoredClientConnection value) =>
        ConnectionBytes + 8L * value.Selection.Repositories.Ids.Count + 32L * (value.KeyNetworks?.Ranges ?? 0);

    public void Tags(Guid authorizationId, StoredClientConnection value, ICollection<SnapshotTag> tags)
    {
        var connection = value.Inputs.Connection;
        tags.Add(Connection(connection.ClientConnectionId));
        // Membership, groups and member API-key overrides of the connection's actor, and tenant-wide client policy (API-key and workspace
        // client policy with its channel groups).
        tags.Add(Member(connection.TenantId, connection.ActorId));
        tags.Add(new(ChangeKind.TenantAccess, connection.TenantId, null));
    }

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        switch (row.Kind)
        {
            case ChangeKind.ClientConnection when Guid.TryParse(row.Key, out var connection):
                tags.Add(Connection(connection));
                break;
            case ChangeKind.MemberAccess when row.TenantId is { } tenant && Guid.TryParse(row.Key, out var actor):
                tags.Add(Member(tenant, actor));
                break;
            case ChangeKind.TenantAccess when row.TenantId is { } tenant:
                tags.Add(new(ChangeKind.TenantAccess, tenant, null));
                break;
            // Sign-in connection state and identity revision; allowed-set changes arrive as TenantAccess.
            case ChangeKind.ConnectionConfiguration:
                tags.Add(SnapshotTag.All);
                break;
        }
    }

    // A load does not know its connection, client or tenant until it finishes.
    public bool MayAffectLoading(Guid authorizationId, ChangeFeedRow row) =>
        row.Kind is ChangeKind.ClientConnection or ChangeKind.MemberAccess or ChangeKind.TenantAccess;

    public Task<SnapshotRefresh<StoredClientConnection>?> RefreshAsync(Guid authorizationId, StoredClientConnection current,
        IReadOnlyList<ChangeFeedRow> rows, CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<StoredClientConnection>?>(null);

    private static SnapshotTag Connection(Guid connection) => new(ChangeKind.ClientConnection, null, connection.ToString());

    private static SnapshotTag Member(Guid tenant, Guid actor) => new(ChangeKind.MemberAccess, tenant, actor.ToString());

    private async Task<StoredClientConnection?> ReadAsync(Guid authorizationId, CancellationToken ct)
    {
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.Identity });
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var connection = await db.ClientConnectionsInScope().AsNoTracking().SingleOrDefaultAsync(x => x.AuthorizationId == authorizationId, ct);
        StoredClientConnection? stored = connection is null ? null : new()
        {
            Inputs = await ClientConnectionAuthority.ReadInputsAsync(db, connection, ct),
            Selection = await ConnectionRepositorySelection.ReadAsync(db, connection, ct),
            KeyNetworks = connection.AllowedNetworks is { } networks ? new(networks) : null
        };
        await transaction.CommitAsync(ct);
        return stored;
    }
}
