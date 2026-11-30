using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Fleet;

public sealed class PlacementConfiguration : IEntityTypeConfiguration<NodeManifestState>, IEntityTypeConfiguration<TenantRoutingState>,
    IEntityTypeConfiguration<DesiredPlacement>, IEntityTypeConfiguration<ObservedPlacement>
{
    public void Configure(EntityTypeBuilder<NodeManifestState> b)
    {
        b.ToTable("node_manifests", "serving", t =>
        {
            t.HasCheckConstraint("node_manifest_revisions", "\"Revision\" > 0");
            t.HasCheckConstraint("node_manifest_readiness", "(\"ReadinessIncarnation\" IS NULL AND \"ReadinessRevision\" IS NULL AND \"LastReadinessAt\" IS NULL) OR (\"ReadinessIncarnation\" IS NOT NULL AND \"ReadinessRevision\" IS NOT NULL AND \"LastReadinessAt\" IS NOT NULL AND \"ReadinessRevision\" > 0 AND \"ReadinessRevision\" <= \"Revision\")");
            t.HasCheckConstraint("node_manifest_refusal", "(\"RefusedRevision\" IS NULL AND \"RefusalCode\" IS NULL AND \"RefusalMessage\" IS NULL AND \"RefusedAt\" IS NULL) OR (\"RefusedRevision\" > 0 AND \"RefusedRevision\" <= \"Revision\" AND \"RefusalCode\" IS NOT NULL AND \"RefusalMessage\" IS NOT NULL AND \"RefusedAt\" IS NOT NULL)");
        });

        b.HasKey(x => x.NodeId);

        b.Property(x => x.NodeId).HasMaxLength(128);
        b.Property(x => x.RefusalCode).HasMaxLength(EngineDiagnostics.MaxCodeLength);
        b.Property(x => x.RefusalMessage).HasMaxLength(EngineDiagnostics.MaxMessageLength);

        b.HasOne<EngineNode>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<EngineIncarnation>().WithMany().HasForeignKey(x => new { x.NodeId, x.ReadinessIncarnation })
            .HasPrincipalKey(x => new { x.NodeId, x.Incarnation }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.InstallationOperational);
    }

    public void Configure(EntityTypeBuilder<TenantRoutingState> b)
    {
        b.ToTable("tenant_routing", "serving", t => t.HasCheckConstraint("tenant_routing_revision", "\"Revision\" > 0"));
        b.HasKey(x => x.TenantId);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<DesiredPlacement> b)
    {
        b.ToTable("desired_placements", "serving", t => t.HasCheckConstraint("desired_assignment_revision", "\"AssignmentRevision\" > 0 AND \"Kind\" = 1"));
        b.HasKey(x => new { x.NodeId, x.BuildId, x.Kind, x.Ordinal });
        b.Property(x => x.NodeId).HasMaxLength(128);
        b.HasAlternateKey(x => new { x.NodeId, x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal });
        b.HasOne<EngineNode>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<IndexArtifact>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal }).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.TenantId, x.RepositoryId });
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ObservedPlacement> b)
    {
        b.ToTable("observed_placements", "serving", t => t.HasCheckConstraint("observed_assignment_state", "\"AssignmentRevision\" > 0 AND \"State\" BETWEEN 1 AND 3"));

        b.HasKey(x => new { x.NodeId, x.BuildId, x.Kind, x.Ordinal });

        b.Property(x => x.NodeId).HasMaxLength(128);
        b.Property(x => x.DiagnosticCode).HasMaxLength(EngineDiagnostics.MaxCodeLength);
        b.Property(x => x.DiagnosticMessage).HasMaxLength(EngineDiagnostics.MaxMessageLength);

        b.HasOne<DesiredPlacement>().WithMany()
            .HasForeignKey(x => new { x.NodeId, x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal })
            .HasPrincipalKey(x => new { x.NodeId, x.TenantId, x.RepositoryId, x.BuildId, x.Kind, x.Ordinal }).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<EngineIncarnation>().WithMany().HasForeignKey(x => new { x.NodeId, x.NodeIncarnation })
            .HasPrincipalKey(x => new { x.NodeId, x.Incarnation }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }
}
