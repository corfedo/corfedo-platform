using System.Collections.Frozen;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Settings;

/// <summary>A tenant's settings as hot paths read them from <see cref="SnapshotStore{TKey, TValue}"/>.</summary>
public sealed record TenantSettings
{
    public required Guid TenantId { get; init; }
    public required long Revision { get; init; }
    public required SearchDiagnosticsVisibility SearchDiagnostics { get; init; }
    public required bool ShowNetworkAddresses { get; init; }
    public required bool MaskCredentials { get; init; }
}

/// <summary>
/// Loads tenant settings by tenant ID; a tenant without a settings row has the defaults. A TenantSettings change row reloads the
/// tenant's value; no other change affects it.
/// </summary>
public sealed class TenantSettingsSource(DbContextOptions<CorfedoDbContext> database) : ISnapshotSource<Guid, TenantSettings>
{
    private const long SettingsBytes = 64;

    public static string Name => "TenantSettings";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.TenantSettings);

    public async Task<TenantSettings?> LoadAsync(Guid tenantId, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.Identity });
        return await ReadAsync(db, tenantId, cancellationToken);
    }

    // The stored settings, or the defaults when the tenant has no row.
    public static async Task<TenantSettings> ReadAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        Value(tenantId, await db.InScope(db.TenantSettings).AsNoTracking().Where(x => x.TenantId == tenantId).TagWith("Tenant settings")
            .SingleOrDefaultAsync(cancellationToken));

    /// <summary>The settings of each tenant, the defaults for a tenant without a row: a reviewed cross-tenant read for system scans.</summary>
    public static async Task<Dictionary<Guid, TenantSettings>> ReadManyAsync(CorfedoDbContext db, Guid[] tenantIds,
        CancellationToken cancellationToken)
    {
        var rows = await db.AcrossTenants(db.TenantSettings).AsNoTracking().Where(x => tenantIds.Contains(x.TenantId))
            .TagWith("Tenant settings of many tenants").ToDictionaryAsync(x => x.TenantId, cancellationToken);
        return tenantIds.ToDictionary(x => x, x => Value(x, rows.GetValueOrDefault(x)));
    }

    private static TenantSettings Value(Guid tenantId, TenantSettingsState? row)
    {
        row ??= new TenantSettingsState { TenantId = tenantId };
        return new()
        {
            TenantId = tenantId, Revision = row.Revision, SearchDiagnostics = row.SearchDiagnostics, ShowNetworkAddresses = row.ShowNetworkAddresses,
            MaskCredentials = row.MaskCredentials
        };
    }

    public long Size(TenantSettings value) => SettingsBytes;

    public void Tags(Guid tenantId, TenantSettings value, ICollection<SnapshotTag> tags) => tags.Add(Tenant(tenantId));

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.TenantSettings && row.TenantId is { } tenant) tags.Add(Tenant(tenant));
    }

    public bool MayAffectLoading(Guid tenantId, ChangeFeedRow row) => row.Kind == ChangeKind.TenantSettings && row.TenantId == tenantId;

    public Task<SnapshotRefresh<TenantSettings>?> RefreshAsync(Guid tenantId, TenantSettings current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<TenantSettings>?>(null);

    private static SnapshotTag Tenant(Guid tenant) => new(ChangeKind.TenantSettings, tenant, null);
}
