using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Intelligence;

// The workspace package directory: per tenant, mutable, rebuildable from the included builds' evidence and findings. Names
// and texts compare and order ordinally (COLLATE "C"), the directory's order.

public sealed class DependencyDirectoryConfiguration : IEntityTypeConfiguration<DependencyDirectory>
{
    public void Configure(EntityTypeBuilder<DependencyDirectory> b)
    {
        b.ToTable("dependency_directories", "intelligence", t => t.HasCheckConstraint("dependency_directory_values",
            "\"Revision\" >= 0 AND \"NextOrdinal\" >= 0 AND \"SetLength\" > 0 AND \"SetLength\" % 1024 = 0 AND \"SetLength\" >= \"NextOrdinal\" "
            + "AND \"Grouping\" >= 0 AND \"RebuildConvergedRevision\" >= 0 AND \"RebuildRequestedRevision\" >= \"RebuildConvergedRevision\""));
        b.HasKey(x => x.TenantId);
        b.Property(x => x.RebuildError).HasMaxLength(2048);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class DependencyDirectoryRepositoryConfiguration : IEntityTypeConfiguration<DependencyDirectoryRepository>
{
    public void Configure(EntityTypeBuilder<DependencyDirectoryRepository> b)
    {
        b.ToTable("dependency_directory_repositories", "intelligence", t => t.HasCheckConstraint("dependency_directory_repository_values",
            "\"Ordinal\" >= 0"));
        b.HasKey(x => new { x.TenantId, x.RepositoryId });
        b.HasOne<DependencyDirectory>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.TenantId, x.Ordinal }).IsUnique();
        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class DependencyDirectoryUseConfiguration : IEntityTypeConfiguration<DependencyDirectoryUse>
{
    public void Configure(EntityTypeBuilder<DependencyDirectoryUse> b)
    {
        b.ToTable("dependency_directory_uses", "intelligence", t => t.HasCheckConstraint("dependency_directory_use_values",
            $"{DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND {DependencyEvidenceMapping.Enum<PackageOrigin>("Origin")}"
            + $" AND {DependencyEvidenceMapping.Enum<DependencyDirectness>("Directness")} AND \"Instances\" > 0"));

        b.HasKey(x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.CanonicalName, x.Origin, x.Text });

        b.HasOne<DependencyDirectoryRepository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .OnDelete(DeleteBehavior.Cascade);

        // A package's rows over given repositories, with the display name for the directory's page of packages.
        b.HasIndex(x => new { x.TenantId, x.Ecosystem, x.CanonicalName, x.RepositoryId }).IncludeProperties(x => x.Name)
            .HasDatabaseName("IX_dependency_directory_uses_by_package");

        b.Property(x => x.CanonicalName).HasMaxLength(512).UseCollation("C");
        b.Property(x => x.Text).HasMaxLength(1024).UseCollation("C");
        b.Property(x => x.Name).HasMaxLength(512).UseCollation("C");

        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class DependencyDirectoryGapConfiguration : IEntityTypeConfiguration<DependencyDirectoryGap>
{
    public void Configure(EntityTypeBuilder<DependencyDirectoryGap> b)
    {
        b.ToTable("dependency_directory_gaps", "intelligence", t => t.HasCheckConstraint("dependency_directory_gap_values",
            $"{DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND {DependencyEvidenceMapping.Enum<DependencyCoverageGap>("Kind")} AND \"Files\" > 0"));
        b.HasKey(x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.Kind });
        b.HasOne<DependencyDirectoryRepository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .OnDelete(DeleteBehavior.Cascade);
        // One ecosystem's gaps over given repositories.
        b.HasIndex(x => new { x.TenantId, x.Ecosystem, x.RepositoryId }).IncludeProperties(x => new { x.Kind, x.Files })
            .HasDatabaseName("IX_dependency_directory_gaps_by_ecosystem");
        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class DependencyWorkspacePackageConfiguration : IEntityTypeConfiguration<DependencyWorkspacePackage>
{
    public void Configure(EntityTypeBuilder<DependencyWorkspacePackage> b)
    {
        // The set is the only source of the repository count: sparse or dense while repositories use the package, neither
        // for a row that carries findings only.
        b.ToTable("dependency_workspace_packages", "intelligence", t =>
        {
            t.HasCheckConstraint("dependency_workspace_package_values",
                $"{DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND \"Versions\" >= 0 AND \"Open\" >= 0 AND \"Uncertain\" >= 0"
                + " AND cardinality(\"Newest\") <= 3 AND cardinality(\"RankCounts\") = 6 AND \"MaxRank\" BETWEEN -1 AND 5");
            t.HasCheckConstraint("dependency_workspace_package_set",
                "CASE WHEN \"Repositories\" = 0 THEN \"Members\" IS NULL AND \"MemberBits\" IS NULL"
                + " ELSE \"Repositories\" > 0 AND (\"Members\" IS NULL) <> (\"MemberBits\" IS NULL)"
                + " AND \"Repositories\" = COALESCE(cardinality(\"Members\"), bit_count(\"MemberBits\")::integer) END");
        });

        b.HasKey(x => new { x.TenantId, x.Ecosystem, x.CanonicalName });

        b.HasOne<DependencyDirectory>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);

        // The directory's order, so a page is an index range and the restricted walk follows it. Migration DependencyDirectory
        // adds the name filter's index on ("TenantId", lower("CanonicalName") COLLATE "C").
        b.HasIndex(x => new { x.TenantId, x.MaxRank, x.Repositories, x.CanonicalName, x.Ecosystem })
            .IsDescending(false, true, true, false, false).HasDatabaseName("IX_dependency_workspace_packages_ranking");

        b.Property(x => x.CanonicalName).HasMaxLength(512).UseCollation("C");
        b.Property(x => x.Name).HasMaxLength(512).UseCollation("C");
        b.Property(x => x.Members).HasColumnType("integer[]");
        b.Property(x => x.MemberBits).HasColumnType("bit varying");
        b.Property(x => x.Newest).HasColumnType("character varying(1024)[]");
        b.Property(x => x.RankCounts).HasColumnType("integer[]");

        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class DependencyWorkspaceVersionConfiguration : IEntityTypeConfiguration<DependencyWorkspaceVersion>
{
    public void Configure(EntityTypeBuilder<DependencyWorkspaceVersion> b)
    {
        b.ToTable("dependency_workspace_versions", "intelligence", t => t.HasCheckConstraint("dependency_workspace_version_values",
            $"{DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND {DependencyEvidenceMapping.Enum<PackageOrigin>("Origin")} AND \"Repositories\" >= 0"
            + " AND \"NameUses\" BETWEEN 0 AND \"Repositories\""));

        b.HasKey(x => new { x.TenantId, x.Ecosystem, x.CanonicalName, x.Origin, x.Text });

        b.HasOne<DependencyWorkspacePackage>().WithMany().HasForeignKey(x => new { x.TenantId, x.Ecosystem, x.CanonicalName })
            .OnDelete(DeleteBehavior.Cascade);

        b.Property(x => x.CanonicalName).HasMaxLength(512).UseCollation("C");
        b.Property(x => x.Text).HasMaxLength(1024).UseCollation("C");
        b.Property(x => x.Name).HasMaxLength(512).UseCollation("C");

        b.Classify(PersistenceClassification.TenantOwned);
    }
}

public sealed class DependencyDirectoryFindingConfiguration : IEntityTypeConfiguration<DependencyDirectoryFinding>
{
    public void Configure(EntityTypeBuilder<DependencyDirectoryFinding> b)
    {
        b.ToTable("dependency_directory_findings", "intelligence", t => t.HasCheckConstraint("dependency_directory_finding_values",
            $"{DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND \"Open\" >= 0 AND \"Uncertain\" >= 0 AND \"Open\" + \"Uncertain\" > 0"
            + " AND cardinality(\"RankCounts\") = 6 AND \"MaxRank\" BETWEEN 0 AND 5"));

        b.HasKey(x => new { x.TenantId, x.RepositoryId, x.Ecosystem, x.CanonicalName });

        b.HasOne<DependencyDirectoryRepository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .OnDelete(DeleteBehavior.Cascade);

        // A package's contributions, for the restricted directory's findings over the caller's repositories.
        b.HasIndex(x => new { x.TenantId, x.Ecosystem, x.CanonicalName });

        b.Property(x => x.CanonicalName).HasMaxLength(512).UseCollation("C");
        b.Property(x => x.RankCounts).HasColumnType("integer[]");

        b.Classify(PersistenceClassification.TenantOwned);
    }
}
