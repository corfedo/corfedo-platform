using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Ai;

public sealed class TranscriptConfiguration : IEntityTypeConfiguration<AgentTranscriptEntry>, IEntityTypeConfiguration<TranscriptUserInput>,
    IEntityTypeConfiguration<TranscriptAssistantText>, IEntityTypeConfiguration<TranscriptToolCall>, IEntityTypeConfiguration<TranscriptToolResult>,
    IEntityTypeConfiguration<TranscriptReasoning>, IEntityTypeConfiguration<TranscriptRuntimeNote>, IEntityTypeConfiguration<TranscriptSegmentStarted>, IEntityTypeConfiguration<AgentStreamEvent>
{
    public void Configure(EntityTypeBuilder<AgentTranscriptEntry> b)
    {
        b.ToTable("transcript", "ai", t => t.HasCheckConstraint("transcript_position", "\"Ordinal\" > 0 AND \"StepNumber\" >= 0"));
        b.HasKey(x => new { x.AgentInstanceId, x.Ordinal });
        b.HasDiscriminator<short>("Kind")
            .HasValue<TranscriptUserInput>(0)
            .HasValue<TranscriptAssistantText>(1)
            .HasValue<TranscriptToolCall>(2)
            .HasValue<TranscriptToolResult>(3)
            .HasValue<TranscriptReasoning>(4)
            .HasValue<TranscriptRuntimeNote>(5)
            .HasValue<TranscriptSegmentStarted>(6);
        b.HasOne<AgentInstance>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<TranscriptUserInput> b)
    {
        b.Property(x => x.Text).HasColumnName("Text");
        Entry(b);
    }

    public void Configure(EntityTypeBuilder<TranscriptAssistantText> b)
    {
        b.Property(x => x.Text).HasColumnName("Text");
        Entry(b);
    }

    public void Configure(EntityTypeBuilder<TranscriptRuntimeNote> b)
    {
        b.Property(x => x.Text).HasColumnName("Text");
        Entry(b);
    }

    public void Configure(EntityTypeBuilder<TranscriptToolCall> b)
    {
        b.Property(x => x.ToolInvocationId).HasColumnName("ToolInvocationId");
        b.Property(x => x.ToolName).HasColumnName("ToolName").HasMaxLength(64);
        // Not run-scoped: a run's replay of earlier runs holds their calls under their own invocation IDs.
        b.HasOne<ToolInvocation>().WithMany().HasForeignKey(x => new { x.TenantId, x.ToolInvocationId })
            .HasPrincipalKey(x => new { x.TenantId, x.ToolInvocationId }).OnDelete(DeleteBehavior.Restrict);
        Entry(b);
    }

    // Shares the tool call's column; that column's foreign key constrains result rows as well.
    public void Configure(EntityTypeBuilder<TranscriptToolResult> b)
    {
        b.Property(x => x.ToolInvocationId).HasColumnName("ToolInvocationId");
        Entry(b);
    }

    public void Configure(EntityTypeBuilder<TranscriptSegmentStarted> b) => Entry(b);

    // Derived entries carry the classification of every transcript row.
    private static void Entry<T>(EntityTypeBuilder<T> b) where T : AgentTranscriptEntry =>
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);

    public void Configure(EntityTypeBuilder<TranscriptReasoning> b)
    {
        b.Property(x => x.Endpoint).HasMaxLength(2048);
        b.Property(x => x.Model).HasMaxLength(200);
        Entry(b);
    }

    public void Configure(EntityTypeBuilder<AgentStreamEvent> b)
    {
        b.ToTable("events", "ai", t => t.HasCheckConstraint("event_identity", "\"Sequence\" > 0 AND \"ExecutionVersion\" >= 0 AND \"Kind\" > 0 AND \"SchemaVersion\" > 0"));
        b.HasKey(x => new { x.RunId, x.Sequence }).HasName("PK_ai_events");
        b.Property(x => x.Kind);
        b.Property(x => x.SchemaVersion);
        b.Property(x => x.Payload).HasColumnType("text")
            .HasConversion(payload => AgentEventPayloads.Serialize(payload), json => AgentEventPayloads.Deserialize(json));
        b.HasOne<AgentRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId })
            .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}
