using Corfedo.Data.Entities.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Indexing;

public sealed class CachePurgeConfiguration : IEntityTypeConfiguration<CachePurge>
{
    public void Configure(EntityTypeBuilder<CachePurge> b)
    {
        b.ToTable("cache_purges", "indexing", t => t.HasCheckConstraint("cache_purge_repository", "\"RepositoryId\" IS NULL OR \"RepositoryId\" > 0"));
        b.HasKey(x => x.Sequence);
        b.Property(x => x.Sequence).UseIdentityAlwaysColumn();
        b.Property(x => x.CreatedAt).HasDefaultValueSql("now()").Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        b.HasIndex(x => x.CreatedAt);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
