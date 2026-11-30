using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Fleet;

public sealed class RepositoryPublicationConfiguration : IEntityTypeConfiguration<RepositoryPublication>
{
    public void Configure(EntityTypeBuilder<RepositoryPublication> b)
    {
        b.ToTable("repository_publications", "serving", t =>
        {
            t.HasCheckConstraint("publication_retention", "(\"RetainedBuildId\" IS NULL AND \"RetainUntil\" IS NULL) OR (\"RetainedBuildId\" IS NOT NULL AND \"RetainUntil\" IS NOT NULL AND \"ServingBuildId\" IS NOT NULL AND \"RetainedBuildId\" <> \"ServingBuildId\")");
            t.HasCheckConstraint("publication_serving_commit", "(\"ServingBuildId\" IS NULL) = (\"ServingCommittedAt\" IS NULL)");
            t.HasCheckConstraint("publication_policy", "(\"PublishedAt\" IS NULL AND \"PublishedPolicyRevision\" IS NULL AND \"PublishedReplicaCount\" IS NULL AND \"PublishedRetentionSeconds\" IS NULL) OR (\"PublishedAt\" IS NOT NULL AND \"PublishedPolicyRevision\" IS NOT NULL AND \"PublishedPolicyRevision\" > 0 AND \"PublishedReplicaCount\" IS NOT NULL AND \"PublishedReplicaCount\" BETWEEN 1 AND 3 AND \"PublishedRetentionSeconds\" IS NOT NULL AND \"PublishedRetentionSeconds\" BETWEEN 30 AND 3600)");
        });

        b.HasKey(x => new { x.TenantId, x.RepositoryId });

        b.HasOne<IndexBuild>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId, x.TargetBuildId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<IndexBuild>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId, x.ServingBuildId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<IndexBuild>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId, x.RetainedBuildId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }
}
