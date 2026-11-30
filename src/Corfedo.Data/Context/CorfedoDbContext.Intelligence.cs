using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<DependencyProjectionState> DependencyProjections => Set<DependencyProjectionState>();
    public DbSet<DependencyProjectionVersion> DependencyProjectionVersions => Set<DependencyProjectionVersion>();
    public DbSet<DependencyFile> DependencyFiles => Set<DependencyFile>();
    public DbSet<DependencyPackage> DependencyPackages => Set<DependencyPackage>();
    public DbSet<DependencyRequirement> DependencyRequirements => Set<DependencyRequirement>();
    public DbSet<DependencyHash> DependencyHashes => Set<DependencyHash>();
    public DbSet<DependencyContext> DependencyContexts => Set<DependencyContext>();
    public DbSet<PublishedDependencyPackage> PublishedDependencyPackages => Set<PublishedDependencyPackage>();
    public DbSet<DependencyDirectory> DependencyDirectories => Set<DependencyDirectory>();
    public DbSet<DependencyDirectoryRepository> DependencyDirectoryRepositories => Set<DependencyDirectoryRepository>();
    public DbSet<DependencyDirectoryUse> DependencyDirectoryUses => Set<DependencyDirectoryUse>();
    public DbSet<DependencyDirectoryGap> DependencyDirectoryGaps => Set<DependencyDirectoryGap>();
    public DbSet<DependencyWorkspacePackage> DependencyWorkspacePackages => Set<DependencyWorkspacePackage>();
    public DbSet<DependencyWorkspaceVersion> DependencyWorkspaceVersions => Set<DependencyWorkspaceVersion>();
    public DbSet<DependencyDirectoryFinding> DependencyDirectoryFindings => Set<DependencyDirectoryFinding>();
    public DbSet<SecurityWorkspace> SecurityWorkspaces => Set<SecurityWorkspace>();
    public DbSet<SecurityRepository> SecurityRepositories => Set<SecurityRepository>();
    public DbSet<SecurityRepositoryKey> SecurityRepositoryKeys => Set<SecurityRepositoryKey>();
    public DbSet<SecurityRepositorySeverityCount> SecurityRepositoryCounts => Set<SecurityRepositorySeverityCount>();
    public DbSet<SecurityWorkspaceKey> SecurityWorkspaceKeys => Set<SecurityWorkspaceKey>();
    public DbSet<SecurityWorkspaceVersion> SecurityWorkspaceVersions => Set<SecurityWorkspaceVersion>();
    public DbSet<AdvisoryFeed> AdvisoryFeeds => Set<AdvisoryFeed>();
    public DbSet<AdvisoryFeedEntry> AdvisoryFeedEntries => Set<AdvisoryFeedEntry>();
    public DbSet<AdvisoryRecord> AdvisoryRecords => Set<AdvisoryRecord>();
    public DbSet<AdvisoryRecordLink> AdvisoryRecordLinks => Set<AdvisoryRecordLink>();
    public DbSet<AdvisoryAffected> AdvisoryAffected => Set<AdvisoryAffected>();
    public DbSet<AdvisoryRange> AdvisoryRanges => Set<AdvisoryRange>();
    public DbSet<AdvisoryRangeEvent> AdvisoryRangeEvents => Set<AdvisoryRangeEvent>();
    public DbSet<AdvisorySeverityEntry> AdvisorySeverities => Set<AdvisorySeverityEntry>();
    public DbSet<AdvisoryReference> AdvisoryReferences => Set<AdvisoryReference>();
    public DbSet<AdvisoryCwe> AdvisoryCwes => Set<AdvisoryCwe>();
    public DbSet<AdvisoryGroup> AdvisoryGroups => Set<AdvisoryGroup>();
    public DbSet<AdvisoryGroupMember> AdvisoryGroupMembers => Set<AdvisoryGroupMember>();
    public DbSet<VulnerabilityFinding> VulnerabilityFindings => Set<VulnerabilityFinding>();
    public DbSet<VulnerabilityFindingMatch> VulnerabilityFindingMatches => Set<VulnerabilityFindingMatch>();
    public DbSet<VulnerabilityFindingTransition> VulnerabilityFindingTransitions => Set<VulnerabilityFindingTransition>();
    public DbSet<VulnerabilityProjection> VulnerabilityProjections => Set<VulnerabilityProjection>();
    public DbSet<VulnerabilityCheckpoint> VulnerabilityCheckpoints => Set<VulnerabilityCheckpoint>();
    public DbSet<VulnerabilityPackageKey> VulnerabilityPackageKeys => Set<VulnerabilityPackageKey>();
    public DbSet<VulnerabilityCoverage> VulnerabilityCoverage => Set<VulnerabilityCoverage>();
    public DbSet<VulnerabilityRangeOverlap> VulnerabilityRangeOverlaps => Set<VulnerabilityRangeOverlap>();
    public DbSet<UpgradeEvaluation> UpgradeEvaluations => Set<UpgradeEvaluation>();
    public DbSet<UpgradeCandidate> UpgradeCandidates => Set<UpgradeCandidate>();

    private void ApplyIntelligenceFilters(ModelBuilder model)
    {
        model.Entity<DependencyProjectionState>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyProjectionVersion>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyFile>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyPackage>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyRequirement>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyHash>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyContext>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<PublishedDependencyPackage>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyDirectory>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyDirectoryRepository>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyDirectoryUse>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyWorkspacePackage>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyWorkspaceVersion>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyDirectoryFinding>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<DependencyDirectoryGap>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SecurityWorkspace>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SecurityRepository>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SecurityRepositoryKey>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SecurityRepositorySeverityCount>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SecurityWorkspaceKey>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SecurityWorkspaceVersion>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<VulnerabilityFinding>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<VulnerabilityFindingTransition>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<VulnerabilityFindingMatch>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<VulnerabilityProjection>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<VulnerabilityCheckpoint>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<VulnerabilityPackageKey>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<VulnerabilityCoverage>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<VulnerabilityRangeOverlap>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
    }
}
