using Corfedo.Data.Entities.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Indexing;

public sealed class IndexArtifactConfiguration : IEntityTypeConfiguration<IndexArtifact>
{
    public void Configure(EntityTypeBuilder<IndexArtifact> b)
    {
        b.ToTable("artifacts", "indexing", t =>
        {
            t.HasCheckConstraint("artifact_content", "\"Kind\" IN (1, 2, 4, 5) AND octet_length(\"ContentHash\") = 32 AND \"SizeBytes\" > 0 AND \"ResidentBytes\" >= 0 AND \"FormatVersion\" = 1");
            t.HasCheckConstraint("artifact_partition", "(\"Kind\" = 1 AND \"PartitionCount\" IS NOT NULL AND \"PartitionCount\" > \"Ordinal\" AND \"Ordinal\" >= 0) OR (\"Kind\" <> 1 AND \"PartitionCount\" IS NULL AND \"Ordinal\" = 0)");
        });

        b.HasKey(x => new { x.BuildId, x.Kind, x.Ordinal });
        b.HasAlternateKey(x => new { x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal });
        b.HasIndex(x => x.ArtifactId).IsUnique();

        b.HasOne<IndexBuildAttempt>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId, x.BuildId, x.AttemptNumber })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId, x.AttemptNumber }).OnDelete(DeleteBehavior.Restrict);

        b.Property(x => x.StorageBackend).HasMaxLength(128);
        b.Property(x => x.StorageKey).HasMaxLength(4096);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}
