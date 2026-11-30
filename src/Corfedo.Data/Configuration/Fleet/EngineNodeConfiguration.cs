using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Fleet;

public sealed class EngineNodeConfiguration : IEntityTypeConfiguration<EngineNode>, IEntityTypeConfiguration<EngineIncarnation>
{
    public void Configure(EntityTypeBuilder<EngineNode> b)
    {
        b.ToTable("engine_nodes", "serving", t =>
        {
            t.HasCheckConstraint("engine_node_identity", "\"NodeId\" ~ '^[A-Za-z0-9_.-]{1,128}$' AND \"NodeId\" NOT IN ('.', '..') AND \"Incarnation\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"Role\" IN (1, 2) AND \"AuthorityRevision\" > 0");
            t.HasCheckConstraint("engine_node_state", "\"State\" BETWEEN 0 AND 1 AND \"ProtocolVersion\" > 0 AND \"ArtifactFormat\" > 0 AND \"OutputRevision\" >= 0 AND \"HeartbeatSequence\" >= 0 AND \"MaximumAssignments\" BETWEEN 0 AND 16384");
            t.HasCheckConstraint("engine_node_health", "\"Health\" BETWEEN 0 AND 2");
            // Registration writes every capacity column. A row from before a column holds 0 there until the node registers again, so
            // placement and claims pass it over.
            t.HasCheckConstraint("engine_node_capacity", "\"MaximumBuildMemoryBytes\" >= 0 AND \"MaximumArtifactBytes\" >= 0 AND cardinality(\"StorageBackends\") <= 16 AND ("
                + "(\"Role\" = 2 AND \"Slots\" BETWEEN 1 AND 64 AND cardinality(\"StorageBackends\") >= 1) "
                + "OR (\"Role\" = 1 AND \"LoadConcurrency\" BETWEEN 1 AND 64 AND \"MaximumDiskBytes\" > 0 AND \"ManagedMemoryBytes\" > 0))");
            t.HasCheckConstraint("engine_node_supported_versions", "cardinality(\"SupportedProtocolVersions\") BETWEEN 1 AND 16 AND cardinality(\"SupportedArtifactFormats\") BETWEEN 1 AND 16 AND 0 < ALL(\"SupportedProtocolVersions\") AND 0 < ALL(\"SupportedArtifactFormats\")");
        });

        b.HasKey(x => x.NodeId);

        b.Property(x => x.NodeId).HasMaxLength(128);
        b.Property(x => x.Role).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.Incarnation).IsConcurrencyToken();
        b.Property(x => x.AuthorityRevision).IsConcurrencyToken();
        b.Property(x => x.EngineRelease).HasMaxLength(128);
        b.Property(x => x.AdvertisedEndpoint).HasMaxLength(2048);
        b.Property(x => x.Zone).HasMaxLength(64);
        b.Property(x => x.ManagedMemoryBytes).HasPrecision(20, 0);
        b.Property(x => x.MaximumDiskBytes).HasPrecision(20, 0);
        b.Property(x => x.MaximumBuildMemoryBytes).HasPrecision(20, 0);
        b.Property(x => x.MaximumArtifactBytes).HasPrecision(20, 0);
        b.Property(x => x.HeartbeatSequence).HasPrecision(20, 0);

        b.Classify(PersistenceClassification.InstallationOperational);
    }

    public void Configure(EntityTypeBuilder<EngineIncarnation> b)
    {
        b.ToTable("engine_incarnations", "serving", t => t.HasCheckConstraint("engine_incarnation_hash", "octet_length(\"RegistrationHash\") = 32 AND \"Incarnation\" <> '00000000-0000-0000-0000-000000000000'::uuid"));
        b.HasKey(x => new { x.NodeId, x.Incarnation });
        b.Property(x => x.NodeId).HasMaxLength(128);
        b.HasOne<EngineNode>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.InstallationOperational, appendOnly: true);
    }
}
