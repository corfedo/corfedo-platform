using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Ai;

public sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>, IEntityTypeConfiguration<ConversationMessage>,
    IEntityTypeConfiguration<Workspace>, IEntityTypeConfiguration<WorkspaceFile>, IEntityTypeConfiguration<FileCitation>,
    IEntityTypeConfiguration<AgentArtifact>
{
    public void Configure(EntityTypeBuilder<Conversation> b)
    {
        b.ToTable("conversations", "ai", t => t.HasCheckConstraint("conversation_state",
            "\"State\" BETWEEN 0 AND 1 AND \"Source\" BETWEEN 0 AND 4 AND \"MessageCount\" >= 0 AND \"LastEvidenceOrdinal\" >= 0 AND \"Revision\" > 0 AND char_length(\"Title\") BETWEEN 1 AND 200"));

        b.HasKey(x => x.ConversationId);
        b.HasAlternateKey(x => new { x.TenantId, x.ConversationId });
        b.HasIndex(x => new { x.TenantId, x.OwnerActorId, x.Source, x.LastActivityAt });
        // The purge scan's deleted conversations.
        b.HasIndex(x => x.LastActivityAt).HasFilter("\"State\" = 1").HasDatabaseName("IX_conversations_deleted");

        b.Property(x => x.Title).HasMaxLength(200);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.Property(x => x.OwnerActorId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.Source).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.OwnerActorId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ConversationMessage> b)
    {
        b.ToTable("messages", "ai", t => t.HasCheckConstraint("message_identity",
            "\"Ordinal\" > 0 AND \"ProfileVersion\" > 0 AND char_length(\"Text\") BETWEEN 1 AND 100000"));

        b.HasKey(x => x.MessageId);
        b.HasAlternateKey(x => new { x.TenantId, x.ConversationId, x.MessageId });
        // The client message ID is the idempotency key of a start, also for the first message of a new conversation.
        b.HasIndex(x => new { x.TenantId, x.AuthorActorId, x.ClientMessageId }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.ConversationId, x.Ordinal }).IsUnique();

        b.Property(x => x.Text).HasMaxLength(100_000);
        b.Property(x => x.RequestFingerprint).HasMaxLength(32);
        b.ComplexProperty(x => x.SourceRestriction, s => s.ToJson());
        b.ComplexCollection(x => x.ContextReferences, s => s.ToJson());

        b.HasOne<Conversation>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.AuthorActorId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentProfileVersion>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProfileId, x.ProfileVersion })
            .HasPrincipalKey(x => new { x.TenantId, x.ProfileId, x.Version }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<Workspace> b)
    {
        b.ToTable("workspaces", "ai");
        b.HasKey(x => x.WorkspaceId);
        b.HasAlternateKey(x => new { x.TenantId, x.ConversationId, x.WorkspaceId });
        b.HasIndex(x => new { x.TenantId, x.ConversationId }).IsUnique();
        b.HasOne<Conversation>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<WorkspaceFile> b)
    {
        b.ToTable("workspace_files", "ai", t => t.HasCheckConstraint("workspace_file_identity",
            $"\"Version\" > 0 AND \"ByteSize\" = octet_length(\"Content\") AND octet_length(\"ContentHash\") = 32 AND char_length(\"Path\") BETWEEN 1 AND {WorkspaceFile.MaximumPathLength}"
            + " AND \"LineCount\" >= 0 AND (\"ToolInvocationId\" IS NULL) = (\"WritePosition\" IS NULL) AND (\"ToolInvocationId\" IS NULL OR \"RunId\" IS NOT NULL)"
            + " AND (\"WritePosition\" IS NULL OR \"WritePosition\" >= 0)"));

        b.HasKey(x => new { x.TenantId, x.WorkspaceId, x.Path, x.Version });
        // Citations name the conversation of their file version.
        b.HasAlternateKey(x => new { x.TenantId, x.ConversationId, x.WorkspaceId, x.Path, x.Version });
        // A tool invocation's writes, by position, are the versions it gets back when it runs again.
        b.HasIndex(x => new { x.TenantId, x.ToolInvocationId, x.WritePosition }).IsUnique();

        b.Property(x => x.Path).HasMaxLength(WorkspaceFile.MaximumPathLength);
        b.Property(x => x.MediaType).HasMaxLength(WorkspaceFile.MaximumMediaTypeLength);

        // The file's run belongs to the workspace's conversation, and its tool invocation to the run.
        b.HasOne<Workspace>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.WorkspaceId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.WorkspaceId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.RunId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ToolInvocation>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<FileCitation> b)
    {
        b.ToTable("file_citations", "ai", t => t.HasCheckConstraint("file_citation_lines",
            "\"Number\" >= 0 AND (\"StartLine\" IS NULL) = (\"EndLine\" IS NULL) AND (\"StartLine\" IS NULL OR (\"StartLine\" > 0 AND \"EndLine\" >= \"StartLine\"))"));
        b.HasKey(x => new { x.TenantId, x.WorkspaceId, x.Path, x.Version, x.Number });
        b.Property(x => x.Path).HasMaxLength(WorkspaceFile.MaximumPathLength);
        b.HasOne<WorkspaceFile>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.WorkspaceId, x.Path, x.Version })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.WorkspaceId, x.Path, x.Version }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ConversationEvidence>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.Ordinal })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.Ordinal }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<AgentArtifact> b)
    {
        b.ToTable("artifacts", "ai", t => t.HasCheckConstraint("artifact_identity",
            $"\"Version\" > 0 AND \"Format\" = 0 AND char_length(\"Name\") BETWEEN 1 AND {AgentArtifact.MaximumNameLength}"));

        b.HasKey(x => x.ArtifactId).HasName("PK_ai_artifacts");
        // A tool invocation returns one artifact, which it gets back when it runs again; a run returns a file version once.
        b.HasIndex(x => new { x.TenantId, x.ToolInvocationId }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.RunId, x.WorkspaceId, x.Path, x.Version }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.ConversationId });

        b.Property(x => x.Name).HasMaxLength(AgentArtifact.MaximumNameLength);
        b.Property(x => x.Path).HasMaxLength(WorkspaceFile.MaximumPathLength);

        // The artifact's file version and run belong to its conversation, and its tool invocation to the run.
        b.HasOne<WorkspaceFile>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.WorkspaceId, x.Path, x.Version })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.WorkspaceId, x.Path, x.Version }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.RunId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ToolInvocation>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}
