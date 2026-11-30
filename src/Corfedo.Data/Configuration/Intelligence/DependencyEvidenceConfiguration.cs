using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace Corfedo.Data.Configuration.Intelligence;

public sealed class DependencyProjectionVersionConfiguration : IEntityTypeConfiguration<DependencyProjectionVersion>
{
    public void Configure(EntityTypeBuilder<DependencyProjectionVersion> b)
    {
        b.ToTable("dependency_versions", "intelligence", t => t.HasCheckConstraint("dependency_version_outcome",
            "(\"Outcome\" = 0 AND \"Error\" IS NULL) OR (\"Outcome\" = 1 AND \"Error\" IS NOT NULL)"));
        b.HasKey(x => x.BuildId);
        b.HasAlternateKey(x => new { x.TenantId, x.RepositoryId, x.BuildId });
        b.HasOne<IndexBuild>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId, x.BuildId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId }).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Error).HasMaxLength(2048);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}

public sealed class DependencyFileConfiguration : IEntityTypeConfiguration<DependencyFile>
{
    public void Configure(EntityTypeBuilder<DependencyFile> b)
    {
        b.ToTable("dependency_files", "intelligence", t => t.HasCheckConstraint("dependency_file_values",
            $"\"FileOrdinal\" >= 0 AND {DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND {DependencyEvidenceMapping.Enum<DependencyFileKind>("Kind")}"
            + $" AND {DependencyEvidenceMapping.Enum<DependencyFileOutcome>("Outcome")} AND \"Bytes\" >= 0 AND {DependencyEvidenceMapping.Optional<ManifestOwnership>("Ownership")}"
            + $" AND (\"Ownership\" IS NOT NULL) = (\"Kind\" = {(int)DependencyFileKind.Manifest} AND \"Outcome\" = {(int)DependencyFileOutcome.Parsed})"
            + $" AND (\"CoveringLockfileOrdinal\" IS NULL OR \"Ownership\" = {(int)ManifestOwnership.Owned})"));

        b.HasKey(x => new { x.BuildId, x.FileOrdinal });

        DependencyEvidenceMapping.OwnedByVersion(b);

        b.Property(x => x.Path).HasMaxLength(4096);
        b.Property(x => x.Format).HasMaxLength(64);
        b.Property(x => x.Code).HasMaxLength(64);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}

public sealed class DependencyPackageConfiguration : IEntityTypeConfiguration<DependencyPackage>
{
    public void Configure(EntityTypeBuilder<DependencyPackage> b)
    {
        b.ToTable("dependency_packages", "intelligence", t => t.HasCheckConstraint("dependency_package_values",
            $"\"PackageOrdinal\" >= 0 AND {DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND {DependencyEvidenceMapping.Optional<DependencyKind>("Kind")}"
            + $" AND {DependencyEvidenceMapping.Enum<DependencyDirectness>("Directness")} AND {DependencyEvidenceMapping.Provenance}"));

        b.HasKey(x => new { x.BuildId, x.PackageOrdinal });

        DependencyEvidenceMapping.OwnedByVersion(b);

        b.HasOne<DependencyFile>().WithMany().HasForeignKey(x => new { x.BuildId, x.FileOrdinal }).OnDelete(DeleteBehavior.NoAction);

        b.Property(x => x.Namespace).HasMaxLength(512);
        b.Property(x => x.Name).HasMaxLength(512);
        b.Property(x => x.CanonicalName).HasMaxLength(512);
        b.Property(x => x.Version).HasMaxLength(256);
        b.Property(x => x.Location).HasMaxLength(4096);
        b.Property(x => x.Source).HasMaxLength(2048);
        b.Property(x => x.Reference).HasMaxLength(1024);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}

public sealed class DependencyRequirementConfiguration : IEntityTypeConfiguration<DependencyRequirement>
{
    public void Configure(EntityTypeBuilder<DependencyRequirement> b)
    {
        b.ToTable("dependency_requirements", "intelligence", t => t.HasCheckConstraint("dependency_requirement_values",
            $"\"RequirementOrdinal\" >= 0 AND {DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND {DependencyEvidenceMapping.Optional<DependencyKind>("Kind")}"
            + $" AND {DependencyEvidenceMapping.Optional<DependencyResolution>("Resolution")}"
            + " AND (\"Resolution\" IS NULL) = (\"ResolvedPackageOrdinal\" IS NULL)"
            + $" AND {DependencyEvidenceMapping.Provenance} AND {DependencyEvidenceMapping.Specification}"));

        b.HasKey(x => new { x.BuildId, x.RequirementOrdinal });

        DependencyEvidenceMapping.OwnedByVersion(b);

        b.HasOne<DependencyFile>().WithMany().HasForeignKey(x => new { x.BuildId, x.FileOrdinal }).OnDelete(DeleteBehavior.NoAction);
        b.HasOne<DependencyPackage>().WithMany().HasForeignKey(x => new { x.BuildId, x.FromPackageOrdinal })
            .OnDelete(DeleteBehavior.NoAction);
        b.HasOne<DependencyPackage>().WithMany().HasForeignKey(x => new { x.BuildId, x.ResolvedPackageOrdinal })
            .OnDelete(DeleteBehavior.NoAction);

        // Package edges in either direction: the parents and the children of an instance.
        b.HasIndex(x => new { x.BuildId, x.ResolvedPackageOrdinal }).HasFilter("\"ResolvedPackageOrdinal\" IS NOT NULL");
        b.HasIndex(x => new { x.BuildId, x.FromPackageOrdinal }).HasFilter("\"FromPackageOrdinal\" IS NOT NULL");
        // Root requirements of given builds by package, index-only for counting the builds that declare each package.
        b.HasIndex(x => new { x.BuildId, x.Ecosystem, x.CanonicalName }).IncludeProperties(x => new { x.TenantId, x.Name })
            .HasFilter("\"FromPackageOrdinal\" IS NULL").HasDatabaseName("IX_dependency_requirements_root_by_build");

        b.Property(x => x.Namespace).HasMaxLength(512);
        b.Property(x => x.Name).HasMaxLength(512);
        b.Property(x => x.CanonicalName).HasMaxLength(512);
        b.Property(x => x.Constraint).HasMaxLength(1024);
        b.Property(x => x.Source).HasMaxLength(2048);
        b.Property(x => x.Reference).HasMaxLength(1024);

        b.HasOne<DependencyContext>().WithMany().HasForeignKey(x => new { x.BuildId, x.ContextOrdinal }).OnDelete(DeleteBehavior.NoAction);

        // Only requirements stated in a context reference one; the others add nothing to the index on import.
        b.HasIndex(x => new { x.BuildId, x.ContextOrdinal }).HasFilter("\"ContextOrdinal\" IS NOT NULL");

        b.Property(x => x.Version).HasMaxLength(256);
        b.Property(x => x.SuppliedValue).HasMaxLength(1024);
        b.Property(x => x.SuppliedPath).HasMaxLength(4096);
        b.Property(x => x.SuppliedProperty).HasMaxLength(512);
        b.Property(x => x.Condition).HasMaxLength(1024);
        b.Property(x => x.GapDetail).HasMaxLength(1024);
        b.Ignore(x => x.EffectiveConstraint);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}

public sealed class DependencyContextConfiguration : IEntityTypeConfiguration<DependencyContext>
{
    public void Configure(EntityTypeBuilder<DependencyContext> b)
    {
        b.ToTable("dependency_contexts", "intelligence", t => t.HasCheckConstraint("dependency_context_values",
            "\"ContextOrdinal\" >= 0 AND \"RefinesContextOrdinal\" IS DISTINCT FROM \"ContextOrdinal\""));
        b.HasKey(x => new { x.BuildId, x.ContextOrdinal });
        DependencyEvidenceMapping.OwnedByVersion(b);
        b.HasOne<DependencyFile>().WithMany().HasForeignKey(x => new { x.BuildId, x.FileOrdinal }).OnDelete(DeleteBehavior.NoAction);
        b.HasOne<DependencyContext>().WithMany().HasForeignKey(x => new { x.BuildId, x.RefinesContextOrdinal })
            .OnDelete(DeleteBehavior.NoAction);
        b.Property(x => x.Name).HasMaxLength(256);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}

public sealed class DependencyHashConfiguration : IEntityTypeConfiguration<DependencyHash>
{
    public void Configure(EntityTypeBuilder<DependencyHash> b)
    {
        b.ToTable("dependency_hashes", "intelligence", t => t.HasCheckConstraint("dependency_hash_values",
            $"\"HashOrdinal\" >= 0 AND {DependencyEvidenceMapping.Enum<DependencyHashKind>("Kind")}"
            + $" AND {DependencyEvidenceMapping.Optional<DependencyHashAlgorithm>("Algorithm")}"
            + " AND num_nonnulls(\"PackageOrdinal\", \"RequirementOrdinal\", \"Name\") = 1"
            + " AND (\"Name\" IS NULL) = (\"Version\" IS NULL)"));

        b.HasKey(x => new { x.BuildId, x.HashOrdinal });

        DependencyEvidenceMapping.OwnedByVersion(b);

        b.HasOne<DependencyFile>().WithMany().HasForeignKey(x => new { x.BuildId, x.FileOrdinal }).OnDelete(DeleteBehavior.NoAction);
        b.HasOne<DependencyPackage>().WithMany().HasForeignKey(x => new { x.BuildId, x.PackageOrdinal }).OnDelete(DeleteBehavior.NoAction);
        b.HasOne<DependencyRequirement>().WithMany().HasForeignKey(x => new { x.BuildId, x.RequirementOrdinal })
            .OnDelete(DeleteBehavior.NoAction);

        // The evidence pages read the hashes of a page of packages or requirements.
        b.HasIndex(x => new { x.BuildId, x.PackageOrdinal }).HasFilter("\"PackageOrdinal\" IS NOT NULL");
        b.HasIndex(x => new { x.BuildId, x.RequirementOrdinal }).HasFilter("\"RequirementOrdinal\" IS NOT NULL");

        b.Property(x => x.Name).HasMaxLength(512);
        b.Property(x => x.Version).HasMaxLength(256);
        b.Property(x => x.Value).HasMaxLength(256);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}

public sealed class PublishedDependencyPackageConfiguration : IEntityTypeConfiguration<PublishedDependencyPackage>
{
    public void Configure(EntityTypeBuilder<PublishedDependencyPackage> b)
    {
        b.ToTable("dependency_published_packages", "intelligence", t => t.HasCheckConstraint("dependency_published_values",
            $"\"PackageOrdinal\" >= 0 AND {DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND {DependencyEvidenceMapping.Enum<PublishedPackageSource>("Source")}"));
        b.HasKey(x => new { x.BuildId, x.PackageOrdinal });
        DependencyEvidenceMapping.OwnedByVersion(b);
        b.HasOne<DependencyFile>().WithMany().HasForeignKey(x => new { x.BuildId, x.FileOrdinal }).OnDelete(DeleteBehavior.NoAction);
        b.Property(x => x.Namespace).HasMaxLength(512);
        b.Property(x => x.Name).HasMaxLength(512);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}

internal static class DependencyEvidenceMapping
{
    public static string Ecosystem(string column) => Enum<DependencyEcosystem>(column);
    public static string Enum<T>(string column) where T : struct, Enum =>
        $"\"{column}\" BETWEEN 0 AND {System.Enum.GetValues<T>().Select(x => Convert.ToInt32(x, System.Globalization.CultureInfo.InvariantCulture)).Max()}";
    public static string Optional<T>(string column) where T : struct, Enum => $"(\"{column}\" IS NULL OR {Enum<T>(column)})";

    // A source needs its kind; a reference is symbolic, a commit or a digest; a location identifies only URL and local sources.
    // IN with a NULL operand is NULL, which a check accepts; COALESCE makes a missing kind fail the rule.
    public static string Provenance { get; } =
        $"{Optional<DependencySourceKind>("SourceKind")} AND {Optional<DependencyReferenceKind>("ReferenceKind")}"
        + " AND (\"Source\" IS NULL OR \"SourceKind\" IS NOT NULL)"
        + $" AND (\"Reference\" IS NULL OR COALESCE(\"ReferenceKind\" IN ({(short)DependencyReferenceKind.Symbolic}, {(short)DependencyReferenceKind.Commit}, {(short)DependencyReferenceKind.Digest}), false))"
        + $" AND (\"ReferenceKind\" IS DISTINCT FROM {(short)DependencyReferenceKind.Location} OR COALESCE(\"SourceKind\" IN ({(short)DependencySourceKind.Url}, {(short)DependencySourceKind.Local}), false))";

    // A gap exactly when the reference kind is not set; a strength exactly for version and range kinds; a version for every
    // version kind and otherwise only for a minimum range; supplied value and path set together.
    public static string Specification { get; } =
        $"{Optional<DependencyStrength>("Strength")} AND {Optional<DependencyGapKind>("GapKind")}"
        + " AND (\"GapKind\" IS NULL) = (\"ReferenceKind\" IS NOT NULL)"
        + $" AND (\"Strength\" IS NOT NULL) = COALESCE(\"ReferenceKind\" IN ({(short)DependencyReferenceKind.Version}, {(short)DependencyReferenceKind.Range}), false)"
        + $" AND (\"Version\" IS NOT NULL OR \"ReferenceKind\" IS DISTINCT FROM {(short)DependencyReferenceKind.Version})"
        + $" AND (\"Version\" IS NULL OR \"ReferenceKind\" = {(short)DependencyReferenceKind.Version}"
        + $" OR \"ReferenceKind\" = {(short)DependencyReferenceKind.Range} AND \"Strength\" = {(short)DependencyStrength.Minimum})"
        + " AND num_nulls(\"SuppliedValue\", \"SuppliedPath\") IN (0, 2)"
        + " AND (\"SuppliedProperty\" IS NULL OR \"SuppliedValue\" IS NOT NULL)"
        + " AND (\"GapDetail\" IS NULL OR \"GapKind\" IS NOT NULL)";

    // Evidence belongs to its build's projection version and is removed with it.
    public static void OwnedByVersion<TEntity>(EntityTypeBuilder<TEntity> b) where TEntity : class
    {
        b.HasOne<DependencyProjectionVersion>().WithMany().HasForeignKey("TenantId", "RepositoryId", "BuildId")
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId }).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>
/// Foreign-key indexes, except for the version reference of dependency evidence: its cascade finds the rows through the
/// primary key, which starts with BuildId, and an index on the tenant tuple roughly triples the import of a large lockfile and
/// slows its deletion.
/// </summary>
public sealed class DependencyEvidenceIndexConvention(ProviderConventionSetBuilderDependencies dependencies) : ForeignKeyIndexConvention(dependencies)
{
    protected override IConventionIndex? CreateIndex(IReadOnlyList<IConventionProperty> properties, bool unique, IConventionEntityTypeBuilder entityTypeBuilder) =>
        entityTypeBuilder.Metadata.GetForeignKeys().Any(x => x.PrincipalEntityType.ClrType == typeof(DependencyProjectionVersion)
            && x.DeclaringEntityType.ClrType != typeof(DependencyProjectionVersion) && x.Properties.SequenceEqual(properties))
            ? null : base.CreateIndex(properties, unique, entityTypeBuilder);
}
