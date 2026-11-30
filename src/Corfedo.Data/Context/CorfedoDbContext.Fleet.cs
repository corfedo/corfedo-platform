using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<EngineNode> EngineNodes => Set<EngineNode>();
    public DbSet<EngineIncarnation> EngineIncarnations => Set<EngineIncarnation>();
    public DbSet<RepositoryPublication> RepositoryPublications => Set<RepositoryPublication>();
    public DbSet<NodeManifestState> NodeManifests => Set<NodeManifestState>();
    public DbSet<TenantRoutingState> TenantRoutingStates => Set<TenantRoutingState>();
    public DbSet<DesiredPlacement> DesiredPlacements => Set<DesiredPlacement>();
    public DbSet<ObservedPlacement> ObservedPlacements => Set<ObservedPlacement>();
    public DbSet<RepositoryReconciliation> RepositoryReconciliations => Set<RepositoryReconciliation>();
    public DbSet<ServingPolicyState> ServingPolicies => Set<ServingPolicyState>();
    public DbSet<FleetObservation> FleetObservations => Set<FleetObservation>();
    private void ApplyServingFilters(ModelBuilder model)
    {
        model.Entity<ServingPolicyState>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<FleetObservation>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<RepositoryPublication>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<RepositoryReconciliation>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantRoutingState>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DesiredPlacement>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ObservedPlacement>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<NodeManifestState>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<EngineNode>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<EngineIncarnation>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
    }
}
