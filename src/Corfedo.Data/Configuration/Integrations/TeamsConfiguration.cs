using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.Secrets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Integrations;

public sealed class TeamsConfiguration : IEntityTypeConfiguration<TeamsApp>, IEntityTypeConfiguration<TeamsPendingBinding>,
    IEntityTypeConfiguration<TeamsInstallation>, IEntityTypeConfiguration<TeamsConversation>, IEntityTypeConfiguration<TeamsLinkPrompt>,
    IEntityTypeConfiguration<TeamsUserAddress>, IEntityTypeConfiguration<TeamsDelivery>
{
    public void Configure(EntityTypeBuilder<TeamsApp> b)
    {
        b.ToTable("teams_apps", "channels", t => t.HasCheckConstraint("teams_app_identity",
            "\"Audience\" BETWEEN 0 AND 1 AND (\"CredentialKind\" IS NULL OR \"CredentialKind\" BETWEEN 0 AND 1)"
            + " AND (\"CredentialKind\" IS NULL) = (\"CredentialSecretId\" IS NULL)"
            + " AND (\"PackageVersion\" IS NULL) = (\"PackageFingerprint\" IS NULL) AND (\"PackageVersion\" IS NULL OR \"PackageVersion\" >= 1)"
            // A tenant app serves its own Entra tenant; a deployment app is configured, so its row has its identity and no credential.
            + " AND (\"TenantId\" IS NOT NULL AND \"Audience\" = 0"
            + " OR \"TenantId\" IS NULL AND \"Audience\" = 1 AND \"ApplicationId\" IS NOT NULL AND \"HomeTenantId\" IS NOT NULL AND \"CredentialSecretId\" IS NULL)"));

        b.HasKey(x => x.AppId);
        b.HasIndex(x => x.ApplicationId).IsUnique();
        b.HasIndex(x => x.TenantId);

        foreach (var immutable in new[] { nameof(TeamsApp.TenantId), nameof(TeamsApp.Audience) })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationApp>().WithOne().HasForeignKey<TeamsApp>(x => x.AppId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SecretEnvelope>().WithMany().HasForeignKey(x => new { x.TenantId, x.CredentialSecretId })
            .HasPrincipalKey(x => new { x.TenantId, x.SecretId }).OnDelete(DeleteBehavior.Restrict);

        b.HasAnnotation(PersistencePolicy.DeploymentRows, true);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<TeamsPendingBinding> b)
    {
        b.ToTable("teams_pending_bindings", "channels", t => t.HasCheckConstraint("teams_pending_binding_state",
            $"char_length(\"TenantName\") BETWEEN 1 AND {TeamsPendingBinding.MaximumTenantNameLength}"
            + " AND (\"Consent\" IS NULL OR \"Consent\" BETWEEN 0 AND 1) AND (\"Consent\" IS NULL) = (\"ConsentAt\" IS NULL)"
            + " AND (\"ConsentTenantId\" IS NOT NULL) = (\"Consent\" IS NOT DISTINCT FROM 0)"
            + " AND (\"End\" IS NULL OR \"End\" BETWEEN 0 AND 2 AND \"Forwarded\") AND (\"End\" IS NULL) = (\"EndedAt\" IS NULL)"
            // Only a granted consent can be confirmed.
            + " AND (\"End\" IS DISTINCT FROM 0 OR \"Consent\" = 0)"));

        b.HasKey(x => x.PendingId);

        b.Property(x => x.TenantName).HasMaxLength(TeamsPendingBinding.MaximumTenantNameLength);
        foreach (var immutable in new[] { nameof(TeamsPendingBinding.TenantId), nameof(TeamsPendingBinding.TenantName), nameof(TeamsPendingBinding.Forwarded) })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationPendingInstall>().WithOne().HasForeignKey<TeamsPendingBinding>(x => x.PendingId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<TeamsInstallation> b)
    {
        b.ToTable("teams_installations", "channels");
        b.HasKey(x => x.InstallationId);
        b.HasOne<IntegrationInstallation>().WithOne().HasForeignKey<TeamsInstallation>(x => new { x.TenantId, x.InstallationId })
            .HasPrincipalKey<IntegrationInstallation>(x => new { x.TenantId, x.InstallationId }).OnDelete(DeleteBehavior.Cascade);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<TeamsConversation> b)
    {
        b.ToTable("teams_conversations", "channels", t => t.HasCheckConstraint("teams_conversation_identity",
            $"\"Kind\" BETWEEN 0 AND 1 AND char_length(\"ConversationId\") BETWEEN 1 AND {IntegrationConversationIds.MaximumChannelLength}"
            + $" AND char_length(\"ServiceUrl\") BETWEEN 1 AND {TeamsLimits.MaximumServiceUrlLength}"
            + " AND (\"RemovedAt\" IS NULL OR \"RemovedAt\" >= \"AddedAt\")"));

        b.HasKey(x => new { x.InstallationId, x.ConversationId });

        b.Property(x => x.ConversationId).HasMaxLength(IntegrationConversationIds.MaximumChannelLength);
        b.Property(x => x.ServiceUrl).HasMaxLength(TeamsLimits.MaximumServiceUrlLength);

        b.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => new { x.TenantId, x.InstallationId })
            .HasPrincipalKey(x => new { x.TenantId, x.InstallationId }).OnDelete(DeleteBehavior.Cascade);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<TeamsLinkPrompt> b)
    {
        b.ToTable("teams_link_prompts", "channels", t => t.HasCheckConstraint("teams_link_prompt_identity",
            $"char_length(\"UserId\") BETWEEN 1 AND {TeamsLimits.MaximumUserIdLength}"
            + $" AND char_length(\"ServiceUrl\") BETWEEN 1 AND {TeamsLimits.MaximumServiceUrlLength}"));

        b.HasKey(x => x.RequestId);

        b.Property(x => x.UserId).HasMaxLength(TeamsLimits.MaximumUserIdLength);
        b.Property(x => x.ServiceUrl).HasMaxLength(TeamsLimits.MaximumServiceUrlLength);
        foreach (var immutable in new[] { nameof(TeamsLinkPrompt.UserId), nameof(TeamsLinkPrompt.ServiceUrl), nameof(TeamsLinkPrompt.Targeted) })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationLinkRequest>().WithOne().HasForeignKey<TeamsLinkPrompt>(x => new { x.TenantId, x.RequestId })
            .HasPrincipalKey<IntegrationLinkRequest>(x => new { x.TenantId, x.RequestId }).OnDelete(DeleteBehavior.Cascade);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<TeamsUserAddress> b)
    {
        b.ToTable("teams_user_addresses", "channels", t => t.HasCheckConstraint("teams_user_address_identity",
            "char_length(\"ExternalUserId\") BETWEEN 1 AND 64"
            + $" AND char_length(\"UserId\") BETWEEN 1 AND {TeamsLimits.MaximumUserIdLength}"
            + $" AND char_length(\"ServiceUrl\") BETWEEN 1 AND {TeamsLimits.MaximumServiceUrlLength}"));

        b.HasKey(x => new { x.InstallationId, x.ExternalUserId });

        b.Property(x => x.ExternalUserId).HasMaxLength(64);
        b.Property(x => x.UserId).HasMaxLength(TeamsLimits.MaximumUserIdLength);
        b.Property(x => x.ServiceUrl).HasMaxLength(TeamsLimits.MaximumServiceUrlLength);

        b.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => new { x.TenantId, x.InstallationId })
            .HasPrincipalKey(x => new { x.TenantId, x.InstallationId }).OnDelete(DeleteBehavior.Cascade);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<TeamsDelivery> b)
    {
        b.ToTable("teams_deliveries", "channels", t => t.HasCheckConstraint("teams_delivery_identity",
            $"\"Kind\" BETWEEN 0 AND 3 AND char_length(\"RecipientUserId\") BETWEEN 1 AND {TeamsLimits.MaximumUserIdLength}"
            + $" AND char_length(\"ServiceUrl\") BETWEEN 1 AND {TeamsLimits.MaximumServiceUrlLength}"
            + $" AND char_length(\"RecipientName\") <= {TeamsDelivery.MaximumRecipientNameLength}"
            // A channel's delivery names its team.
            + " AND (\"Kind\" = 2) = (\"TeamId\" IS NOT NULL)"
            + " AND \"State\" BETWEEN 0 AND 4 AND (\"State\" <> 2 OR \"StreamId\" IS NOT NULL AND \"StreamStartedAt\" IS NOT NULL)"
            + " AND (\"State\" <> 3 OR \"ProgressMessageId\" IS NOT NULL) AND \"StreamSequence\" >= 0 AND \"AnswerMessages\" >= 0"));

        b.HasKey(x => x.RunId);

        b.Property(x => x.RecipientUserId).HasMaxLength(TeamsLimits.MaximumUserIdLength);
        b.Property(x => x.ServiceUrl).HasMaxLength(TeamsLimits.MaximumServiceUrlLength);
        b.Property(x => x.RecipientName).HasMaxLength(TeamsDelivery.MaximumRecipientNameLength);
        b.Property(x => x.RequestActivityId).HasMaxLength(TeamsDelivery.MaximumActivityIdLength);
        b.Property(x => x.StreamId).HasMaxLength(TeamsDelivery.MaximumActivityIdLength);
        b.Property(x => x.ProgressMessageId).HasMaxLength(TeamsDelivery.MaximumActivityIdLength);
        b.Property(x => x.TeamId).HasMaxLength(IntegrationConversationIds.MaximumChannelLength);
        foreach (var immutable in new[]
        {
            nameof(TeamsDelivery.RecipientUserId),
            nameof(TeamsDelivery.RecipientName),
            nameof(TeamsDelivery.RequestActivityId),
            nameof(TeamsDelivery.ServiceUrl),
            nameof(TeamsDelivery.Kind),
            nameof(TeamsDelivery.TeamId)
        })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationDelivery>().WithOne().HasForeignKey<TeamsDelivery>(x => new { x.TenantId, x.RunId })
            .HasPrincipalKey<IntegrationDelivery>(x => new { x.TenantId, x.RunId }).OnDelete(DeleteBehavior.Cascade);

        b.Classify(PersistenceClassification.TenantOwned);
    }
}
