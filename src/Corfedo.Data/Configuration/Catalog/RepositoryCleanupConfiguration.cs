using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Catalog;

public sealed class RepositoryCleanupConfiguration : IEntityTypeConfiguration<RepositoryCleanupIntent>
{
    public void Configure(EntityTypeBuilder<RepositoryCleanupIntent> b)
    {
        b.ToTable("repository_cleanup", "catalog", t => t.HasCheckConstraint("repository_cleanup_fence", "\"FenceRevision\" > 0"));
        b.HasKey(x => new { x.TenantId, x.RepositoryId });
        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.FenceRevision).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.RequestedAt).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
