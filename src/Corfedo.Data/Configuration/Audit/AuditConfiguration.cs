using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Corfedo.Data.Entities.Audit;

namespace Corfedo.Data.Configuration.Audit;

public sealed class AuditConfiguration : IEntityTypeConfiguration<AuditEvent>, IEntityTypeConfiguration<AuditEventReference>
{
    public const int ActionLength = 128;
    public const int SourceNameLength = 64;
    public const int KeyLength = 512;
    public const int LabelLength = 200;
    public const int MaximumDetailBytes = 4096;

    public void Configure(EntityTypeBuilder<AuditEvent> b)
    {
        b.ToTable("events", "audit", t =>
        {
            t.HasCheckConstraint("audit_events_values", "\"Action\" <> '' AND \"SubjectKey\" <> ''"
                + " AND \"ActorId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"ChangeSetId\" <> '00000000-0000-0000-0000-000000000000'::uuid"
                + " AND \"Source\" BETWEEN 1 AND 7 AND \"SubjectKind\" BETWEEN 1 AND 27"
                + $" AND (\"Detail\" IS NULL OR octet_length(\"Detail\"::text) <= {MaximumDetailBytes})");
            t.HasCheckConstraint("audit_events_source_name", "(\"SourceName\" <> '') = (\"Source\" IN (4, 5))");
            t.HasCheckConstraint("audit_events_channel", "(\"Channel\" IS NOT NULL) = (\"Source\" = 1) AND (\"Origin\" IS NOT NULL) = (\"Source\" = 1)"
                + " AND (\"Channel\" IS NULL OR \"Channel\" BETWEEN 1 AND 6) AND (\"Origin\" IS NULL OR \"Origin\" BETWEEN 1 AND 6)");
            t.HasCheckConstraint("audit_events_credential", "(\"CredentialKind\" IS NULL) = (\"CredentialReference\" IS NULL)"
                + " AND (\"CredentialKind\" IS NULL OR \"CredentialKind\" BETWEEN 1 AND 4)");
            t.HasCheckConstraint("audit_events_run", "(\"RunId\" IS NULL) = (\"ToolInvocationId\" IS NULL)"
                + " AND (\"RunId\" IS NULL OR (\"Source\" = 1 AND \"Channel\" = 4 AND \"CredentialKind\" IS NULL AND \"UserAgent\" IS NULL"
                + " AND \"ClientName\" IS NULL AND \"ClientVersion\" IS NULL AND \"NetworkAddress\" IS NULL))");
        });

        b.HasKey(x => x.AuditEventId);

        b.Property(x => x.Action).HasMaxLength(ActionLength);
        b.Property(x => x.SourceName).HasMaxLength(SourceNameLength);
        b.Property(x => x.UserAgent).HasMaxLength(512);
        b.Property(x => x.ClientName).HasMaxLength(128);
        b.Property(x => x.ClientVersion).HasMaxLength(64);
        b.Property(x => x.NetworkAddress).HasMaxLength(64);
        b.Property(x => x.SubjectKey).HasMaxLength(KeyLength);
        b.Property(x => x.SubjectLabel).HasMaxLength(LabelLength);
        b.Property(x => x.Detail).HasColumnType("jsonb");

        // Every ordered index ends in the paging cursor (CreatedAt, AuditEventId); UUIDv7 does not order by itself.
        b.HasIndex(x => new { x.TenantId, x.CreatedAt, x.AuditEventId });
        b.HasIndex(x => new { x.TenantId, x.ActorId, x.CreatedAt, x.AuditEventId });
        // Category filters list their actions; without it a rare category scans every tenant's rows.
        b.HasIndex(x => new { x.TenantId, x.Action, x.CreatedAt, x.AuditEventId });
        b.HasIndex(x => x.ChangeSetId);

        b.Classify(PersistenceClassification.HistoricalAudit, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<AuditEventReference> b)
    {
        b.ToTable("event_references", "audit", t => t.HasCheckConstraint("audit_event_references_values",
            "\"Key\" <> '' AND \"Role\" BETWEEN 1 AND 11 AND \"Kind\" BETWEEN 1 AND 27"));
        b.HasKey(x => new { x.AuditEventId, x.Role, x.Kind, x.Key });
        b.Property(x => x.Key).HasMaxLength(KeyLength);
        b.Property(x => x.Label).HasMaxLength(LabelLength);
        b.HasOne<AuditEvent>().WithMany().HasForeignKey(x => x.AuditEventId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.TenantId, x.Kind, x.Key, x.CreatedAt, x.AuditEventId });
        b.Classify(PersistenceClassification.HistoricalAudit, appendOnly: true);
    }
}
