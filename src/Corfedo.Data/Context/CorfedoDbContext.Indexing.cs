using Corfedo.Data.Entities.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<CompletionCapacity> CompletionCapacities => Set<CompletionCapacity>();
    public DbSet<IndexBuildAttempt> IndexBuildAttempts => Set<IndexBuildAttempt>();
    public DbSet<IndexBuild> IndexBuilds => Set<IndexBuild>();
    public DbSet<IndexArtifact> IndexArtifacts => Set<IndexArtifact>();
    public DbSet<StorageOrphan> StorageOrphans => Set<StorageOrphan>();
    public DbSet<CachePurge> CachePurges => Set<CachePurge>();
    public DbSet<CredentialFingerprintKey> CredentialFingerprintKeys => Set<CredentialFingerprintKey>();
    private void ApplyIndexingFilters(ModelBuilder model)
    {
        model.Entity<IndexBuildAttempt>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IndexBuild>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IndexArtifact>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<CachePurge>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<CredentialFingerprintKey>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
    }
}
