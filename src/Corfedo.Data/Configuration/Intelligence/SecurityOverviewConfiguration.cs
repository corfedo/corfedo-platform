using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Intelligence;

// The security overview's read model: per tenant, derived from findings and rebuildable from them. Names and versions
// compare and order ordinally (COLLATE "C"). The repository rows have no foreign key to catalog.repositories: checking one
// takes a key-share lock on the repository row, which conflicts with the exclusive lock analysis takes; cleanup and the
// reconciliation remove a repository's rows.

internal static class SecurityOverviewMapping
{
    // Counts per severity rank 0–5.
    public static string Ranks(string column) => $"cardinality(\"{column}\") = 6";

    // The highest rank with a count, -1 without.
    public static string Rank(string column) => $"\"{column}\" BETWEEN -1 AND 5";
}

public sealed class SecurityWorkspaceConfiguration : IEntityTypeConfiguration<SecurityWorkspace>
{
    public void Configure(EntityTypeBuilder<SecurityWorkspace> b)
    {
        b.ToTable("security_workspaces", "intelligence", t => t.HasCheckConstraint("security_workspace_values", "\"Version\" >= 0"));
        b.HasKey(x => x.TenantId);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class SecurityRepositoryConfiguration : IEntityTypeConfiguration<SecurityRepository>
{
    public void Configure(EntityTypeBuilder<SecurityRepository> b)
    {
        b.ToTable("security_repositories", "intelligence");
        b.HasKey(x => new { x.TenantId, x.RepositoryId });
        b.HasOne<SecurityWorkspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class SecurityRepositoryKeyConfiguration : IEntityTypeConfiguration<SecurityRepositoryKey>
{
    public void Configure(EntityTypeBuilder<SecurityRepositoryKey> b)
    {
        b.ToTable("security_repository_keys", "intelligence", t => t.HasCheckConstraint("security_repository_key_values",
            $"{DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND \"Open\" >= 0 AND \"Uncertain\" >= 0 AND \"Open\" + \"Uncertain\" > 0"
            + $" AND \"Concrete\" BETWEEN 0 AND \"Open\" AND \"Installed\" BETWEEN 0 AND \"Concrete\" AND {SecurityOverviewMapping.Ranks("OpenRanks")}"
            + $" AND {SecurityOverviewMapping.Ranks("ConcreteRanks")} AND {SecurityOverviewMapping.Rank("MaxRank")}"
            + $" AND {SecurityOverviewMapping.Rank("ConcreteMaxRank")}"));

        // Leads with the repository, for the maintenance job and the restricted reads.
        b.HasKey(x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId });

        b.HasOne<SecurityRepository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Cascade);

        // A key's rows over the repositories, for display names and the upgrade walk.
        b.HasIndex(x => new { x.TenantId, x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId })
            .HasDatabaseName("IX_security_repository_keys_by_key");

        b.Property(x => x.CanonicalName).HasMaxLength(AdvisoryLimits.Value).UseCollation("C");
        b.Property(x => x.Subject).HasMaxLength(AdvisoryLimits.Value).UseCollation("C");
        b.Property(x => x.PackageName).HasMaxLength(AdvisoryLimits.Value).UseCollation("C");
        b.Property(x => x.OpenRanks).HasColumnType("integer[]");
        b.Property(x => x.ConcreteRanks).HasColumnType("integer[]");

        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class SecurityRepositoryCountConfiguration : IEntityTypeConfiguration<SecurityRepositorySeverityCount>
{
    public void Configure(EntityTypeBuilder<SecurityRepositorySeverityCount> b)
    {
        b.ToTable("security_repository_counts", "intelligence", t => t.HasCheckConstraint("security_repository_count_values",
            $"\"SeverityRank\" BETWEEN 0 AND 5 AND {DependencyEvidenceMapping.Enum<DependencyDirectness>("Directness")} AND \"Open\" >= 0 AND \"Uncertain\" >= 0"
            + " AND \"Open\" + \"Uncertain\" > 0"));
        b.HasKey(x => new { x.TenantId, x.RepositoryId, x.SeverityRank, x.Directness });
        b.HasOne<SecurityRepository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Cascade);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class SecurityWorkspaceKeyConfiguration : IEntityTypeConfiguration<SecurityWorkspaceKey>
{
    public void Configure(EntityTypeBuilder<SecurityWorkspaceKey> b)
    {
        b.ToTable("security_workspace_keys", "intelligence", t => t.HasCheckConstraint("security_workspace_key_values",
            $"{DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND \"Repositories\" >= 0 AND \"Open\" >= 0 AND \"Uncertain\" >= 0"
            + " AND \"Open\" + \"Uncertain\" > 0 AND \"Concrete\" BETWEEN 0 AND \"Open\" AND \"Installed\" BETWEEN 0 AND \"Concrete\""
            + $" AND {SecurityOverviewMapping.Ranks("OpenRanks")} AND {SecurityOverviewMapping.Ranks("ConcreteRanks")}"
            + $" AND {SecurityOverviewMapping.Rank("MaxRank")}"));

        b.HasKey(x => new { x.TenantId, x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId });

        b.HasOne<SecurityWorkspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);

        // The needs-attention order over keys with open findings.
        b.HasIndex(x => new { x.TenantId, x.MaxRank, x.Repositories, x.GroupId, x.CanonicalName, x.Subject })
            .IsDescending(false, true, true, false, false, false).HasFilter("\"Open\" > 0").HasDatabaseName("IX_security_workspace_keys_ranking");

        b.Property(x => x.CanonicalName).HasMaxLength(AdvisoryLimits.Value).UseCollation("C");
        b.Property(x => x.Subject).HasMaxLength(AdvisoryLimits.Value).UseCollation("C");
        b.Property(x => x.OpenRanks).HasColumnType("integer[]");
        b.Property(x => x.ConcreteRanks).HasColumnType("integer[]");

        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class SecurityWorkspaceVersionConfiguration : IEntityTypeConfiguration<SecurityWorkspaceVersion>
{
    public void Configure(EntityTypeBuilder<SecurityWorkspaceVersion> b)
    {
        b.ToTable("security_workspace_versions", "intelligence", t => t.HasCheckConstraint("security_workspace_version_values",
            $"{DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND \"ConcreteOpen\" > 0 AND \"Installed\" BETWEEN 0 AND \"ConcreteOpen\""
            + $" AND {SecurityOverviewMapping.Ranks("ConcreteRanks")} AND \"ConcreteMaxRank\" BETWEEN 0 AND 5"));

        b.HasKey(x => new { x.TenantId, x.Ecosystem, x.CanonicalName, x.Subject });

        b.HasOne<SecurityWorkspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);

        // The upgrade walk's bound: highest concrete rank, then concrete open findings.
        b.HasIndex(x => new { x.TenantId, x.ConcreteMaxRank, x.ConcreteOpen }).IsDescending(false, true, true)
            .HasDatabaseName("IX_security_workspace_versions_bound");

        b.Property(x => x.CanonicalName).HasMaxLength(AdvisoryLimits.Value).UseCollation("C");
        b.Property(x => x.Subject).HasMaxLength(AdvisoryLimits.Value).UseCollation("C");
        b.Property(x => x.ConcreteRanks).HasColumnType("integer[]");

        b.Classify(PersistenceClassification.TenantOwned);
    }
}
