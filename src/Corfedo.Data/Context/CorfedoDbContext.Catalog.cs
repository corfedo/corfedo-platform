using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<Repository> Repositories => Set<Repository>();
    public DbSet<TenantCatalogueState> TenantCatalogueStates => Set<TenantCatalogueState>();
    public DbSet<RepositoryCleanupIntent> RepositoryCleanupIntents => Set<RepositoryCleanupIntent>();
    public DbSet<DiscoveryRule> DiscoveryRules => Set<DiscoveryRule>();
    public DbSet<DiscoveryRun> DiscoveryRuns => Set<DiscoveryRun>();
    public DbSet<DiscoveryLink> DiscoveryLinks => Set<DiscoveryLink>();
    public DbSet<DiscoveryRuleEntry> DiscoveryRuleEntries => Set<DiscoveryRuleEntry>();
    public DbSet<ForgeConnection> ForgeConnections => Set<ForgeConnection>();
    public DbSet<ForgeThrottle> ForgeThrottles => Set<ForgeThrottle>();
    public DbSet<ChangeCheckRun> ChangeCheckRuns => Set<ChangeCheckRun>();
    public DbSet<RepositoryConnection> RepositoryConnections => Set<RepositoryConnection>();
    public DbSet<RepositoryIndexConfiguration> RepositoryIndexConfigurations => Set<RepositoryIndexConfiguration>();
    public DbSet<RepositoryActorGrant> RepositoryActorGrants => Set<RepositoryActorGrant>();
    public DbSet<RepositoryGroupGrant> RepositoryGroupGrants => Set<RepositoryGroupGrant>();
    public DbSet<SavedRepositoryContext> SavedRepositoryContexts => Set<SavedRepositoryContext>();
    public DbSet<SavedContextRepository> SavedContextRepositories => Set<SavedContextRepository>();
    public DbSet<SearchHistoryEntry> SearchHistoryEntries => Set<SearchHistoryEntry>();
    public DbSet<SearchHistoryPreference> SearchHistoryPreferences => Set<SearchHistoryPreference>();

    private void ApplyCatalogFilters(ModelBuilder model)
    {
        model.Entity<DiscoveryRule>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ChangeCheckRun>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DiscoveryRun>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DiscoveryLink>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DiscoveryRuleEntry>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<Repository>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantCatalogueState>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<RepositoryCleanupIntent>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ForgeConnection>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<RepositoryConnection>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<RepositoryIndexConfiguration>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<RepositoryActorGrant>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<RepositoryGroupGrant>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SavedRepositoryContext>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SavedContextRepository>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SearchHistoryEntry>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId)
            .HasQueryFilter(CorfedoQueryFilters.ActorPrivacy, x => x.ActorId == _actorId);
        model.Entity<SearchHistoryPreference>().HasQueryFilter(CorfedoQueryFilters.ActorPrivacy, x => x.ActorId == _actorId);
    }
}
