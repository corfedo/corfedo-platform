using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Secrets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Ai;

public sealed class AiSettingsConfiguration : IEntityTypeConfiguration<AiProviderConnection>, IEntityTypeConfiguration<AiModelPrice>,
    IEntityTypeConfiguration<AiModelLimit>, IEntityTypeConfiguration<AgentProfile>, IEntityTypeConfiguration<AgentProfileVersion>,
    IEntityTypeConfiguration<AgentProfileGroup>,
    IEntityTypeConfiguration<AiTenantSettings>, IEntityTypeConfiguration<AiActorSpendingLimit>, IEntityTypeConfiguration<AiTenantMonthlySpend>,
    IEntityTypeConfiguration<AiActorMonthlySpend>, IEntityTypeConfiguration<RevokedCredential>
{
    internal const int MoneyPrecision = 18, MoneyScale = 8;

    public void Configure(EntityTypeBuilder<AiProviderConnection> b)
    {
        b.ToTable("provider_connections", "ai", t => t.HasCheckConstraint("provider_connection_state",
            "\"Kind\" BETWEEN 0 AND 8 AND \"Protocol\" BETWEEN 0 AND 3 AND \"CredentialKind\" BETWEEN 0 AND 3 AND \"Revision\" > 0"
            + " AND char_length(\"Name\") BETWEEN 1 AND 200 AND jsonb_typeof(\"Settings\") = 'object'"
            + " AND (\"IsDeleted\" OR \"CredentialRef\" IS NOT NULL) AND (\"LastTestFailure\" IS NULL OR \"LastTestFailure\" BETWEEN 0 AND 4)"
            + " AND cardinality(\"Models\") <= 1000"));

        b.HasKey(x => x.ProviderConnectionId);
        b.HasAlternateKey(x => new { x.TenantId, x.ProviderConnectionId });
        b.HasIndex(x => new { x.TenantId, x.Name }).IsUnique().HasFilter("NOT \"IsDeleted\"");

        b.Property(x => x.Name).HasMaxLength(200);
        b.Property(x => x.Settings).HasColumnType("jsonb")
            .HasConversion(settings => AiProviderSettings.Serialize(settings), json => AiProviderSettings.Deserialize(json));
        b.Property(x => x.Kind).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.Protocol).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.Revision).IsConcurrencyToken();

        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SecretEnvelope>().WithMany().HasForeignKey(x => new { x.TenantId, x.CredentialRef })
            .HasPrincipalKey(x => new { x.TenantId, x.SecretId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AiModelPrice> b)
    {
        b.ToTable("model_prices", "ai", t => t.HasCheckConstraint("model_price_values",
            "\"FromInputTokens\" >= 0 AND char_length(\"Model\") BETWEEN 1 AND 200 AND \"InputPerMillion\" >= 0 AND \"OutputPerMillion\" >= 0"
            + " AND \"CacheReadPerMillion\" >= 0 AND \"CacheWritePerMillion\" >= 0 AND \"ReasoningPerMillion\" >= 0"));

        b.HasKey(x => new { x.TenantId, x.ProviderConnectionId, x.Model, x.FromInputTokens });

        b.Property(x => x.Model).HasMaxLength(200);
        foreach (var rate in new[]
        {
            nameof(AiModelPrice.InputPerMillion),
            nameof(AiModelPrice.OutputPerMillion),
            nameof(AiModelPrice.CacheReadPerMillion),
            nameof(AiModelPrice.CacheWritePerMillion),
            nameof(AiModelPrice.ReasoningPerMillion)
        })
            b.Property(rate).HasPrecision(MoneyPrecision, MoneyScale);

        b.HasOne<AiProviderConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProviderConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProviderConnectionId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AiModelLimit> b)
    {
        b.ToTable("model_limits", "ai", t => t.HasCheckConstraint("model_limit_values",
            "char_length(\"Model\") BETWEEN 1 AND 200 AND \"ContextWindow\" BETWEEN 1000 AND 10000000"
            + " AND \"MaximumOutputTokens\" BETWEEN 1 AND 1000000 AND \"MaximumOutputTokens\" < \"ContextWindow\""));
        b.HasKey(x => new { x.TenantId, x.ProviderConnectionId, x.Model });
        b.Property(x => x.Model).HasMaxLength(200);
        b.HasOne<AiProviderConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProviderConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProviderConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AgentProfile> b)
    {
        b.ToTable("profiles", "ai", t => t.HasCheckConstraint("profile_state",
            "\"Availability\" BETWEEN 0 AND 1 AND \"CurrentVersion\" > 0 AND \"Revision\" > 0 AND char_length(\"Name\") BETWEEN 1 AND 200"));
        b.HasKey(x => x.ProfileId);
        b.HasAlternateKey(x => new { x.TenantId, x.ProfileId });
        b.HasIndex(x => new { x.TenantId, x.Name }).IsUnique().HasFilter("NOT \"IsDeleted\"");
        b.Property(x => x.Name).HasMaxLength(200);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AgentProfileVersion> b)
    {
        b.ToTable("profile_versions", "ai", t =>
        {
            t.HasCheckConstraint("profile_version_identity", "\"Version\" > 0 AND char_length(\"Model\") BETWEEN 1 AND 200 AND char_length(\"Description\") <= 1000");
            t.HasCheckConstraint("profile_version_instructions", "\"Instructions\" IS NULL OR char_length(\"Instructions\") BETWEEN 1 AND 4000");
        });

        b.HasKey(x => new { x.TenantId, x.ProfileId, x.Version });

        b.Property(x => x.Description).HasMaxLength(1000);
        b.Property(x => x.Model).HasMaxLength(200);
        b.Property(x => x.SubagentModel).HasMaxLength(200);
        b.Property(x => x.Instructions).HasMaxLength(4000);
        b.ComplexProperty(x => x.Settings, s =>
        {
            s.ToJson();
            s.HasPropertyAnnotation(PersistencePolicy.Immutable, true);
        });

        b.HasOne<AgentProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProfileId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProfileId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AiProviderConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProviderConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProviderConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Actor>().WithMany().HasForeignKey(x => x.CreatedByActorId).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<AgentProfileGroup> b)
    {
        b.ToTable("profile_groups", "ai");
        b.HasKey(x => new { x.TenantId, x.ProfileId, x.GroupId });
        b.HasOne<AgentProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProfileId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProfileId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Group>().WithMany().HasForeignKey(x => new { x.TenantId, x.GroupId })
            .HasPrincipalKey(x => new { x.TenantId, x.GroupId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AiTenantSettings> b)
    {
        b.ToTable("tenant_settings", "ai", t =>
        {
            t.HasCheckConstraint("ai_tenant_settings_limits", "\"Revision\" >= 0 AND (\"TenantMonthlyLimit\" IS NULL OR \"TenantMonthlyLimit\" >= 0)"
                + " AND (\"ActorMonthlyLimit\" IS NULL OR \"ActorMonthlyLimit\" >= 0)");
            t.HasCheckConstraint("ai_tenant_settings_instructions", "\"Instructions\" IS NULL OR char_length(\"Instructions\") BETWEEN 1 AND 4000");
            t.HasCheckConstraint("ai_tenant_settings_client_agents", "(NOT \"ApiAgentEnabled\" OR \"ApiAgentProfileId\" IS NOT NULL)"
                + " AND (NOT \"McpAgentEnabled\" OR \"McpAgentProfileId\" IS NOT NULL)");
            t.HasCheckConstraint("ai_tenant_settings_agent_traces", "\"OwnRunTraces\" BETWEEN 0 AND 15 AND (\"OwnRunTraces\" = 0 OR \"OwnRunTraces\" & 1 = 1)"
                + " AND \"EveryRunTraces\" IN (0, 1, 3, 9, 11)");
        });

        // Explicit key names keep the ai tables from renaming keys of same-named tables in other schemas.
        b.HasKey(x => x.TenantId).HasName("PK_ai_tenant_settings");

        b.Property(x => x.TenantMonthlyLimit).HasPrecision(MoneyPrecision, MoneyScale);
        b.Property(x => x.ActorMonthlyLimit).HasPrecision(MoneyPrecision, MoneyScale);
        b.Property(x => x.Instructions).HasMaxLength(4000);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.Property(x => x.OwnRunTraces).HasDefaultValue(AgentTraceLevels.Structure | AgentTraceLevels.Content | AgentTraceLevels.Costs)
            .HasSentinel((AgentTraceLevels)(-1));
        b.Property(x => x.EveryRunTraces).HasDefaultValue(AgentTraceLevels.None);
        // Spending inserts the row with its key and revision only; client agents start turned off.
        b.Property(x => x.ApiAgentEnabled).HasDefaultValue(false);
        b.Property(x => x.McpAgentEnabled).HasDefaultValue(false);

        b.HasOne<Tenant>().WithOne().HasForeignKey<AiTenantSettings>(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.DefaultProfileId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProfileId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.ApiAgentProfileId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProfileId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.McpAgentProfileId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProfileId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AiActorSpendingLimit> b)
    {
        b.ToTable("actor_spending_limits", "ai", t => t.HasCheckConstraint("actor_spending_limit_value", "\"MonthlyLimit\" >= 0"));
        b.HasKey(x => new { x.TenantId, x.ActorId });
        b.Property(x => x.MonthlyLimit).HasPrecision(MoneyPrecision, MoneyScale);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AiTenantMonthlySpend> b)
    {
        b.ToTable("tenant_monthly_spend", "ai", t => t.HasCheckConstraint("tenant_monthly_spend_value", "\"Amount\" >= 0 AND extract(day FROM \"Month\") = 1"));
        b.HasKey(x => new { x.TenantId, x.Month });
        b.Property(x => x.Amount).HasPrecision(MoneyPrecision, MoneyScale);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AiActorMonthlySpend> b)
    {
        b.ToTable("actor_monthly_spend", "ai", t => t.HasCheckConstraint("actor_monthly_spend_value", "\"Amount\" >= 0 AND extract(day FROM \"Month\") = 1"));
        b.HasKey(x => new { x.TenantId, x.ActorId, x.Month });
        b.Property(x => x.Amount).HasPrecision(MoneyPrecision, MoneyScale);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<RevokedCredential> b)
    {
        b.ToTable("revoked_credentials", "ai", t => t.HasCheckConstraint("revoked_credential_revision", "\"Revision\" >= 0"));
        b.HasKey(x => new { x.TenantId, x.CredentialReference });
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
