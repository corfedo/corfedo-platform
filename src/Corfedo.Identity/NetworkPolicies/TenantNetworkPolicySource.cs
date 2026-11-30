using System.Collections.Frozen;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.NetworkPolicies;

/// <summary>A workspace's network allowlist as matched at admission; <see cref="Workspace"/> is null when the workspace has none.</summary>
public sealed record TenantNetworkAccess
{
    public static readonly TenantNetworkAccess Unrestricted = new();

    public NetworkAllowList? Workspace { get; init; }
}

/// <summary>
/// Loads workspace network allowlists by tenant ID, as ranges built once per load. A workspace without an allowlist loads
/// <see cref="TenantNetworkAccess.Unrestricted"/>, so its absence is held too. A value depends on its tenant's access announcements, which
/// network policy changes record.
/// </summary>
public sealed class TenantNetworkPolicySource(DbContextOptions<CorfedoDbContext> database) : ISnapshotSource<Guid, TenantNetworkAccess>
{
    private const long PolicyBytes = 128;
    private const long RangeBytes = 32;

    public static string Name => "TenantNetworkPolicy";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.TenantAccess);

    public async Task<TenantNetworkAccess?> LoadAsync(Guid tenantId, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.Identity });
        var networks = await db.AcrossTenants(db.NetworkPolicies).AsNoTracking()
            .Where(x => x.TenantId == tenantId).Select(x => x.AllowedNetworks).SingleOrDefaultAsync(cancellationToken);
        return networks is null ? TenantNetworkAccess.Unrestricted : new() { Workspace = new(networks) };
    }

    public long Size(TenantNetworkAccess value) => PolicyBytes + RangeBytes * (value.Workspace?.Ranges ?? 0);

    public void Tags(Guid tenantId, TenantNetworkAccess value, ICollection<SnapshotTag> tags) => tags.Add(Tenant(tenantId));

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.TenantAccess && row.TenantId is { } tenant) tags.Add(Tenant(tenant));
    }

    public bool MayAffectLoading(Guid tenantId, ChangeFeedRow row) => row.Kind == ChangeKind.TenantAccess && row.TenantId == tenantId;

    public Task<SnapshotRefresh<TenantNetworkAccess>?> RefreshAsync(Guid tenantId, TenantNetworkAccess current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<TenantNetworkAccess>?>(null);

    private static SnapshotTag Tenant(Guid tenant) => new(ChangeKind.TenantAccess, tenant, null);
}
