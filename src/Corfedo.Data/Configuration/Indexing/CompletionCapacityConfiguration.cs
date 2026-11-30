using Corfedo.Data.Entities.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Indexing;

public sealed class CompletionCapacityConfiguration : IEntityTypeConfiguration<CompletionCapacity>
{
    public void Configure(EntityTypeBuilder<CompletionCapacity> b)
    {
        b.ToTable("completion_capacity", "indexing", t =>
        {
            t.HasCheckConstraint("capacity_single_row", "\"Id\" = 1");
            t.HasCheckConstraint("capacity_bounds", """
                "MaximumOutstanding" > 0 AND "MaximumOutstandingPerTenant" > 0 AND "BudgetBytes" >= 0 AND "Outstanding" >= 0
                AND "UnattributedBytes" >= 0 AND "ChargeBytes" >= "UnattributedBytes" AND "HeadroomBytes" >= 0
                """);
            t.HasCheckConstraint("capacity_configured", """
                ("ConfiguredAt" IS NULL AND "BudgetBytes" = 0) OR ("ConfiguredAt" IS NOT NULL AND "BudgetBytes" > 0)
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.Id).ValueGeneratedNever();

        b.Classify(PersistenceClassification.InstallationOperational);
    }
}

public sealed class StorageOrphanConfiguration : IEntityTypeConfiguration<StorageOrphan>
{
    public void Configure(EntityTypeBuilder<StorageOrphan> b)
    {
        b.ToTable("storage_orphans", "indexing", t => t.HasCheckConstraint("orphan_bytes", "\"Bytes\" >= 0 AND \"LastObservedAt\" >= \"FirstObservedAt\""));
        b.HasKey(x => x.Key);
        b.Property(x => x.Key).HasMaxLength(4096);
        b.Classify(PersistenceClassification.InstallationOperational);
    }
}
