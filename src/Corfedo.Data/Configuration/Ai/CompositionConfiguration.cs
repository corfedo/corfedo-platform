using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Ai;

public sealed class CompositionConfiguration : IEntityTypeConfiguration<AgentRunComposition>, IEntityTypeConfiguration<AiToolDefinition>,
    IEntityTypeConfiguration<AgentRunTool>, IEntityTypeConfiguration<AiPromptDefinition>, IEntityTypeConfiguration<AgentRunPrompt>
{
    public void Configure(EntityTypeBuilder<AgentRunComposition> b)
    {
        b.ToTable("run_compositions", "ai", t =>
        {
            t.HasCheckConstraint("run_composition_channel", "\"OutputChannel\" BETWEEN 0 AND 3");
            t.HasCheckConstraint("run_composition_output_schema", "octet_length(\"OutputSchema\") <= 32768");
        });
        b.HasKey(x => x.RunId);
        b.HasOne<AgentRun>().WithOne().HasForeignKey<AgentRunComposition>(x => new { x.TenantId, x.RunId })
            .HasPrincipalKey<AgentRun>(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<AiToolDefinition> b)
    {
        b.ToTable("tool_definitions", "ai", t => t.HasCheckConstraint("tool_definition_identity",
            "octet_length(\"Hash\") = 32 AND \"Kind\" BETWEEN 0 AND 1 AND char_length(\"Name\") BETWEEN 1 AND 64"));
        b.HasKey(x => new { x.TenantId, x.Hash });
        b.Property(x => x.Name).HasMaxLength(64);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<AgentRunTool> b)
    {
        b.ToTable("run_tools", "ai", t => t.HasCheckConstraint("run_tool_position", "\"Ordinal\" >= 0 AND \"Composition\" BETWEEN 0 AND 2"));
        b.HasKey(x => new { x.RunId, x.Composition, x.Ordinal });
        b.HasIndex(x => new { x.TenantId, x.ToolDefinitionHash });
        b.HasOne<AgentRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId })
            .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AiToolDefinition>().WithMany().HasForeignKey(x => new { x.TenantId, x.ToolDefinitionHash })
            .HasPrincipalKey(x => new { x.TenantId, x.Hash }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<AiPromptDefinition> b)
    {
        b.ToTable("prompt_definitions", "ai", t => t.HasCheckConstraint("prompt_definition_hash", "octet_length(\"Hash\") = 32"));
        b.HasKey(x => new { x.TenantId, x.Hash });
        b.ComplexCollection(x => x.Sections, s => s.ToJson());
        b.ComplexCollection(x => x.Omissions, s => s.ToJson());
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<AgentRunPrompt> b)
    {
        b.ToTable("run_prompts", "ai", t => t.HasCheckConstraint("run_prompt_composition", "\"Composition\" BETWEEN 0 AND 2"));
        b.HasKey(x => new { x.RunId, x.Composition });
        b.HasIndex(x => new { x.TenantId, x.PromptHash });
        b.HasOne<AgentRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId })
            .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AiPromptDefinition>().WithMany().HasForeignKey(x => new { x.TenantId, x.PromptHash })
            .HasPrincipalKey(x => new { x.TenantId, x.Hash }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
}
