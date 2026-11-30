using System.Collections.Frozen;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;
using Corfedo.Identity.Sessions;

namespace Corfedo.Identity.SignIn;

/// <summary>The enabled connections of an existing tenant's allowed set, the preferred one first.</summary>
public sealed record TenantSignInPolicy
{
    public required Guid TenantId { get; init; }
    public required IReadOnlyList<AllowedSignInConnection> Connections { get; init; }
}

public sealed record AllowedSignInConnection
{
    public required Guid ConnectionId { get; init; }
    public required string Name { get; init; }
    public required bool Preferred { get; init; }
}

/// <summary>
/// Loads tenant sign-in policies by tenant ID. A value depends on its tenant's access announcements, which cover the allowed set, and its
/// connections' configuration announcements.
/// </summary>
public sealed class TenantSignInPolicySource(DbContextOptions<CorfedoDbContext> database) : ISnapshotSource<Guid, TenantSignInPolicy>
{
    private const long PolicyBytes = 256;
    private const long ConnectionBytes = 320;

    public static string Name => "TenantSignInPolicy";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.TenantAccess, ChangeKind.ConnectionConfiguration);

    public async Task<TenantSignInPolicy?> LoadAsync(Guid tenantId, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.Identity });
        return await SessionAdmission.ReadPolicy(db, tenantId, cancellationToken);
    }

    public long Size(TenantSignInPolicy value) => PolicyBytes + ConnectionBytes * value.Connections.Count;

    public void Tags(Guid tenantId, TenantSignInPolicy value, ICollection<SnapshotTag> tags) => tags.Add(Tenant(tenantId));

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind is ChangeKind.TenantAccess or ChangeKind.ConnectionConfiguration && row.TenantId is { } tenant) tags.Add(Tenant(tenant));
        else if (row.Kind == ChangeKind.ConnectionConfiguration) tags.Add(SnapshotTag.All);
    }

    public bool MayAffectLoading(Guid tenantId, ChangeFeedRow row) =>
        row.Kind is ChangeKind.TenantAccess or ChangeKind.ConnectionConfiguration && (row.TenantId == tenantId || row.TenantId is null);

    public Task<SnapshotRefresh<TenantSignInPolicy>?> RefreshAsync(Guid tenantId, TenantSignInPolicy current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<TenantSignInPolicy>?>(null);

    private static SnapshotTag Tenant(Guid tenant) => new(ChangeKind.TenantAccess, tenant, null);
}
