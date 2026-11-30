using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Intelligence;

public sealed class DependencyProjectionConfiguration : IEntityTypeConfiguration<DependencyProjectionState>
{
    public void Configure(EntityTypeBuilder<DependencyProjectionState> b)
    {
        b.ToTable("dependency_projections", "intelligence", t => t.HasCheckConstraint("projection_state", "\"ProcessingState\" BETWEEN 0 AND 2"));
        b.HasKey(x => new { x.TenantId, x.RepositoryId });
        b.HasOne<IndexBuild>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId, x.DesiredBuildId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<IndexBuild>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId, x.AppliedBuildId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId }).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.LastError).HasMaxLength(2048);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
