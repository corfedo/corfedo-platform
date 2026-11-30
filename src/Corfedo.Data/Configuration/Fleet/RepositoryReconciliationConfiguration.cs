using Corfedo.Work;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Fleet;

public sealed class RepositoryReconciliationConfiguration : IEntityTypeConfiguration<RepositoryReconciliation>
{
    public void Configure(EntityTypeBuilder<RepositoryReconciliation> b)
    {
        b.ToTable("repository_reconciliation", "serving", t =>
        {
            t.HasCheckConstraint("reconciliation_outcome", "\"EvaluatedPolicyRevision\" >= 0 AND \"Outcome\" BETWEEN 0 AND 7");
            t.HasCheckConstraint("reconciliation_replicas", "\"DesiredReplicaCount\" BETWEEN 1 AND 3 AND \"ServingReadyReplicaCount\" >= 0 AND \"TargetReadyReplicaCount\" >= 0 AND \"EligibleNodeCount\" >= 0 AND \"WaitingReason\" BETWEEN 0 AND 6");
        });

        b.HasKey(x => new { x.TenantId, x.RepositoryId });

        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);

        b.Property(x => x.LastError).HasMaxLength(128);
        b.Property(x => x.EvaluatedPolicyRevision).HasDefaultValue(0L);
        b.Property(x => x.DesiredReplicaCount).HasDefaultValue(1);
        // Demand inserts a record before its first evaluation, which writes the counts and the waiting reason.
        b.Property(x => x.ServingReadyReplicaCount).HasDefaultValue(0);
        b.Property(x => x.TargetReadyReplicaCount).HasDefaultValue(0);
        b.Property(x => x.EligibleNodeCount).HasDefaultValue(0);
        b.Property(x => x.WaitingReason).HasDefaultValue(PlacementWaitingReason.None);

        b.HasReconciliation(FleetReconcileSources.Repositories);

        b.Classify(PersistenceClassification.TenantOwned);
    }
}
