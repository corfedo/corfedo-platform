using Corfedo.Work;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Secrets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Integrations;

public sealed class IntegrationConfiguration : IEntityTypeConfiguration<IntegrationApp>, IEntityTypeConfiguration<IntegrationAppCheck>, IEntityTypeConfiguration<SlackApp>, IEntityTypeConfiguration<IntegrationPendingInstall>, IEntityTypeConfiguration<IntegrationInstallation>, IEntityTypeConfiguration<IntegrationAccountLink>,
    IEntityTypeConfiguration<IntegrationLinkRequest>, IEntityTypeConfiguration<IntegrationLinkAttempt>, IEntityTypeConfiguration<IntegrationConversationBinding>,
    IEntityTypeConfiguration<IntegrationInboundRecord>, IEntityTypeConfiguration<IntegrationInboundUnanswered>, IEntityTypeConfiguration<IntegrationDelivery>, IEntityTypeConfiguration<IntegrationDeliveryUpload>,
    IEntityTypeConfiguration<SlackDelivery>, IEntityTypeConfiguration<IntegrationSession>, IEntityTypeConfiguration<IntegrationSessionRequest>, IEntityTypeConfiguration<IntegrationInboundReply>,
    IEntityTypeConfiguration<SlackSocketLease>, IEntityTypeConfiguration<IntegrationSend>
{
    // A session, binding or delivery names its provider conversation: a channel, and a thread that is empty when the channel names it.
    private static readonly string ConversationIds =
        $"char_length(\"ExternalChannelId\") BETWEEN 1 AND {IntegrationConversationIds.MaximumChannelLength} AND char_length(\"ExternalThreadId\") <= {IntegrationConversationIds.MaximumThreadLength}";

    public void Configure(EntityTypeBuilder<IntegrationApp> b)
    {
        b.ToTable("integration_apps", "channels", t => t.HasCheckConstraint("integration_app_state",
            $"\"Provider\" BETWEEN 1 AND 2 AND \"State\" BETWEEN 0 AND 2 AND \"Revision\" > 0 AND char_length(\"Name\") BETWEEN 1 AND {IntegrationApp.MaximumNameLength}"));

        b.HasKey(x => x.AppId);
        b.HasIndex(x => x.TenantId);

        b.Property(x => x.Name).HasMaxLength(IntegrationApp.MaximumNameLength);
        b.Property(x => x.Revision).IsConcurrencyToken();
        foreach (var immutable in new[] { nameof(IntegrationApp.Provider), nameof(IntegrationApp.TenantId), nameof(IntegrationApp.CreatedAt) })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);

        b.HasAnnotation(PersistencePolicy.DeploymentRows, true);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<IntegrationAppCheck> b)
    {
        // A check has finished with either a success or a failure, and only a failure has a code.
        b.ToTable("integration_app_checks", "channels", t => t.HasCheckConstraint("integration_app_check_outcome",
            "(\"SucceededAt\" IS NOT NULL OR \"FailedAt\" IS NOT NULL) AND (\"FailedAt\" IS NULL) = (\"FailureCode\" IS NULL)"));
        b.HasKey(x => x.AppId);
        b.Property(x => x.FailureCode).HasMaxLength(IntegrationAppCheck.MaximumFailureCodeLength);
        b.HasOne<IntegrationApp>().WithMany().HasForeignKey(x => x.AppId).OnDelete(DeleteBehavior.Cascade);
        b.Classify(PersistenceClassification.InstallationOperational);
    }

    public void Configure(EntityTypeBuilder<SlackApp> b)
    {
        // Ingress is HTTP (0) or Socket Mode (1), and a Slack app ID is an A followed by up to 31 capital letters or digits.
        b.ToTable("slack_apps", "channels", t => t.HasCheckConstraint("slack_app_identity",
            "\"Ingress\" BETWEEN 0 AND 1 AND (\"SlackAppId\" IS NULL OR \"SlackAppId\" ~ '^A[A-Z0-9]{1,31}$')"
            // A deployment app is configured, so its row has its identity and no secrets.
            + " AND (\"TenantId\" IS NOT NULL OR \"SlackAppId\" IS NOT NULL AND \"ClientId\" IS NOT NULL"
            + " AND \"ClientSecretId\" IS NULL AND \"SigningSecretId\" IS NULL AND \"AppTokenSecretId\" IS NULL AND \"Ingress\" = 0)"));

        b.HasKey(x => x.AppId);
        b.HasIndex(x => x.SlackAppId).IsUnique();
        b.HasIndex(x => x.TenantId);

        b.Property(x => x.SlackAppId).HasMaxLength(32);
        b.Property(x => x.ClientId).HasMaxLength(64);
        foreach (var immutable in new[] { nameof(SlackApp.TenantId), nameof(SlackApp.Ingress) })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationApp>().WithOne().HasForeignKey<SlackApp>(x => x.AppId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SecretEnvelope>().WithMany().HasForeignKey(x => new { x.TenantId, x.ClientSecretId })
            .HasPrincipalKey(x => new { x.TenantId, x.SecretId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SecretEnvelope>().WithMany().HasForeignKey(x => new { x.TenantId, x.AppTokenSecretId })
            .HasPrincipalKey(x => new { x.TenantId, x.SecretId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<VerificationSecret>().WithMany().HasForeignKey(x => new { x.TenantId, x.SigningSecretId })
            .HasPrincipalKey(x => new { x.TenantId, x.SecretId }).OnDelete(DeleteBehavior.Restrict);

        b.HasAnnotation(PersistencePolicy.DeploymentRows, true);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<SlackSocketLease> b)
    {
        b.ToTable("slack_socket_leases", "channels", t => t.HasCheckConstraint("slack_socket_lease_slot",
            $"\"Slot\" >= 0 AND \"Slot\" < {SlackSocketLease.MaximumSlots} AND \"Generation\" > 0"));
        b.HasKey(x => new { x.AppId, x.Slot });
        b.HasOne<SlackApp>().WithMany().HasForeignKey(x => x.AppId).OnDelete(DeleteBehavior.Cascade);
        b.Classify(PersistenceClassification.InstallationOperational);
    }

    public void Configure(EntityTypeBuilder<IntegrationPendingInstall> b)
    {
        b.ToTable("integration_pending_installs", "channels", t => t.HasCheckConstraint("integration_pending_install_times", "\"ExpiresAt\" > \"CreatedAt\""));

        b.HasKey(x => x.PendingId);
        b.HasIndex(x => new { x.TenantId, x.ActorId });

        foreach (var immutable in new[]
        {
            nameof(IntegrationPendingInstall.ActorId),
            nameof(IntegrationPendingInstall.SessionId),
            nameof(IntegrationPendingInstall.AppId),
            nameof(IntegrationPendingInstall.ExpiresAt),
            nameof(IntegrationPendingInstall.ProfileId)
        })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);
        b.ComplexProperty(x => x.Selection, s => s.ToJson());

        b.HasOne<IntegrationApp>().WithMany().HasForeignKey(x => x.AppId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<IntegrationInstallation> b)
    {
        // State 3 means uninstalled and is set together with its time. Workspace and bot IDs are bounded, and the channel and scope lists
        // stay small enough to read whole.
        b.ToTable("integration_installations", "channels", t => t.HasCheckConstraint("integration_installation_state",
            "\"Provider\" BETWEEN 1 AND 2 AND \"State\" BETWEEN 0 AND 3 AND (\"State\" = 3) = (\"UninstalledAt\" IS NOT NULL) AND \"AccessRevision\" > 0 AND \"Revision\" > 0"
            + " AND char_length(\"ExternalWorkspaceId\") BETWEEN 1 AND 64 AND char_length(\"BotUserId\") BETWEEN 1 AND 64"
            + " AND \"ChannelMode\" BETWEEN 0 AND 2 AND jsonb_array_length(\"Channels\") <= 200 AND cardinality(\"Scopes\") <= 100"));

        b.HasKey(x => x.InstallationId);
        b.HasAlternateKey(x => new { x.TenantId, x.InstallationId });
        // One installation per app and workspace that is not uninstalled. The exclusion constraint
        // "EX_integration_installations_workspace_tenant" (migration SlackWorkspaceTenantExclusion) keeps every installation of an app in
        // one workspace, uninstalled ones included, with one tenant.
        b.HasIndex(x => new { x.AppId, x.ExternalWorkspaceId }).IsUnique().HasFilter("\"State\" <> 3");

        b.Property(x => x.ExternalWorkspaceId).HasMaxLength(64);
        b.Property(x => x.ExternalWorkspaceName).HasMaxLength(200);
        b.Property(x => x.BotUserId).HasMaxLength(64);
        b.Property(x => x.Revision).IsConcurrencyToken();
        foreach (var immutable in new[]
        {
            nameof(IntegrationInstallation.Provider),
            nameof(IntegrationInstallation.AppId),
            nameof(IntegrationInstallation.ExternalWorkspaceId),
            nameof(IntegrationInstallation.InstalledByActorId)
        })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);
        b.ComplexProperty(x => x.Selection, s => s.ToJson());
        b.ComplexCollection(x => x.Channels, c => c.ToJson());

        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<IntegrationApp>().WithMany().HasForeignKey(x => x.AppId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SecretEnvelope>().WithMany().HasForeignKey(x => new { x.TenantId, x.CredentialSecretId })
            .HasPrincipalKey(x => new { x.TenantId, x.SecretId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<IntegrationAccountLink> b)
    {
        b.ToTable("integration_account_links", "channels", t => t.HasCheckConstraint("integration_account_link_identity",
            "char_length(\"ExternalUserId\") BETWEEN 1 AND 64"));

        b.HasKey(x => x.LinkId);
        b.HasIndex(x => new { x.InstallationId, x.ExternalUserId }).IsUnique();
        b.HasIndex(x => new { x.InstallationId, x.ActorId }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.ActorId });

        b.Property(x => x.ExternalUserId).HasMaxLength(64);
        b.Property(x => x.ExternalDisplayName).HasMaxLength(200);

        b.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => new { x.TenantId, x.InstallationId })
            .HasPrincipalKey(x => new { x.TenantId, x.InstallationId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<IntegrationLinkRequest> b)
    {
        b.ToTable("integration_link_requests", "channels", t => t.HasCheckConstraint("integration_link_request_identity",
            "char_length(\"ExternalUserId\") BETWEEN 1 AND 64 AND \"ExpiresAt\" > \"CreatedAt\""));

        b.HasKey(x => x.RequestId);
        b.HasAlternateKey(x => new { x.TenantId, x.RequestId });
        b.HasIndex(x => new { x.InstallationId, x.ExternalUserId });

        b.Property(x => x.ExternalUserId).HasMaxLength(64);
        b.Property(x => x.ExternalDisplayName).HasMaxLength(200);
        b.Property(x => x.PromptChannelId).HasMaxLength(IntegrationConversationIds.MaximumChannelLength);
        b.Property(x => x.PromptMessageId).HasMaxLength(64);
        foreach (var immutable in new[]
        {
            nameof(IntegrationLinkRequest.InstallationId),
            nameof(IntegrationLinkRequest.ExternalUserId),
            nameof(IntegrationLinkRequest.PromptChannelId),
            nameof(IntegrationLinkRequest.PromptMessageId),
            nameof(IntegrationLinkRequest.ExpiresAt)
        })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => new { x.TenantId, x.InstallationId })
            .HasPrincipalKey(x => new { x.TenantId, x.InstallationId }).OnDelete(DeleteBehavior.Cascade);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<IntegrationLinkAttempt> b)
    {
        b.ToTable("integration_link_attempts", "channels", t => t.HasCheckConstraint("integration_link_attempt_identity",
            "char_length(\"CodeVerifier\") BETWEEN 43 AND 128 AND \"ExpiresAt\" > \"CreatedAt\""));

        b.HasKey(x => x.AttemptId);
        b.HasIndex(x => new { x.TenantId, x.RequestId });
        b.HasIndex(x => new { x.TenantId, x.ActorId });

        b.Property(x => x.CodeVerifier).HasMaxLength(128);
        foreach (var immutable in new[]
        {
            nameof(IntegrationLinkAttempt.RequestId),
            nameof(IntegrationLinkAttempt.SessionId),
            nameof(IntegrationLinkAttempt.ActorId),
            nameof(IntegrationLinkAttempt.CodeVerifier)
        })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationLinkRequest>().WithMany().HasForeignKey(x => new { x.TenantId, x.RequestId })
            .HasPrincipalKey(x => new { x.TenantId, x.RequestId }).OnDelete(DeleteBehavior.Cascade);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<IntegrationConversationBinding> b)
    {
        b.ToTable("integration_conversation_bindings", "channels", t => t.HasCheckConstraint("integration_conversation_binding_identity",
            ConversationIds + " AND \"AccessRevision\" > 0"));
        b.HasKey(x => new { x.InstallationId, x.ExternalChannelId, x.ExternalThreadId, x.ActorId });
        b.HasIndex(x => new { x.TenantId, x.ConversationId });
        b.Property(x => x.ExternalChannelId).HasMaxLength(IntegrationConversationIds.MaximumChannelLength);
        b.Property(x => x.ExternalThreadId).HasMaxLength(IntegrationConversationIds.MaximumThreadLength);
        b.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => new { x.TenantId, x.InstallationId })
            .HasPrincipalKey(x => new { x.TenantId, x.InstallationId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<IntegrationInboundRecord> b)
    {
        // A record with an installation also names its tenant; only events and activities (kind 0 or 3) can be questions.
        b.ToTable("integration_inbound_records", "channels", t =>
        {
            t.HasCheckConstraint("integration_inbound_record_identity",
                $"\"Provider\" BETWEEN 1 AND 2 AND \"Kind\" BETWEEN 0 AND 3 AND char_length(\"DeduplicationKey\") BETWEEN 1 AND {IntegrationInboundRecord.MaximumDeduplicationKeyLength}"
                + " AND (\"InstallationId\" IS NULL OR \"TenantId\" IS NOT NULL) AND (\"Question\" IS NULL OR \"Question\" BETWEEN 1 AND 2 AND \"Kind\" IN (0, 3))");
            // A failure ends the processing, so its request keeps no body; only a processing that gave up has a code.
            t.HasCheckConstraint("integration_inbound_record_failure",
                "(\"Failure\" IS NULL OR \"Failure\" BETWEEN 0 AND 1 AND \"Payload\" IS NULL) AND (\"FailureCode\" IS NULL OR \"Failure\" = 0)"
                + $" AND (\"FailureCode\" IS NULL OR char_length(\"FailureCode\") BETWEEN 1 AND {IntegrationInboundRecord.MaximumFailureCodeLength})");
        });

        b.HasKey(x => x.InboundId);
        b.HasIndex(x => new { x.AppId, x.Kind, x.DeduplicationKey }).IsUnique();
        b.HasIndex(x => new { x.InstallationId, x.ReceivedAt });
        // Delivery health reads an installation's newest questions, however many other events it receives.
        b.HasIndex(x => new { x.InstallationId, x.ReceivedAt }, "IX_integration_inbound_records_questions")
            .HasFilter("\"Question\" IS NOT NULL");

        b.Property(x => x.DeduplicationKey).HasMaxLength(IntegrationInboundRecord.MaximumDeduplicationKeyLength);
        b.Property(x => x.FailureCode).HasMaxLength(IntegrationInboundRecord.MaximumFailureCodeLength);
        b.HasLease(IntegrationInboundLeases.Source);
        foreach (var immutable in new[]
        {
            nameof(IntegrationInboundRecord.AppId),
            nameof(IntegrationInboundRecord.Provider),
            nameof(IntegrationInboundRecord.Kind),
            nameof(IntegrationInboundRecord.DeduplicationKey),
            nameof(IntegrationInboundRecord.TenantId),
            nameof(IntegrationInboundRecord.InstallationId),
            nameof(IntegrationInboundRecord.Question),
            nameof(IntegrationInboundRecord.ReceivedAt)
        })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => new { x.TenantId, x.InstallationId })
            .HasPrincipalKey(x => new { x.TenantId, x.InstallationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.InstallationOperational);
    }

    public void Configure(EntityTypeBuilder<IntegrationInboundUnanswered> b)
    {
        b.ToTable("integration_inbound_unanswered", "channels", t => t.HasCheckConstraint("integration_inbound_unanswered_reason",
            "\"Reason\" BETWEEN 1 AND 6"));
        b.HasKey(x => x.InboundId);
        b.HasOne<IntegrationInboundRecord>().WithMany().HasForeignKey(x => x.InboundId).OnDelete(DeleteBehavior.Cascade);
        b.Classify(PersistenceClassification.InstallationOperational);
    }

    public void Configure(EntityTypeBuilder<IntegrationDelivery> b)
    {
        b.ToTable("integration_deliveries", "channels", t => t.HasCheckConstraint("integration_delivery_state",
            "\"State\" BETWEEN 0 AND 3 AND \"Cursor\" >= 0 AND \"Revision\" > 0"
            + " AND " + ConversationIds
            // A failure is recorded with its code and time; a failed delivery failed at least once.
            + " AND \"Attempts\" >= 0 AND (\"Attempts\" = 0) = (\"LastFailedAt\" IS NULL) AND (\"LastErrorCode\" IS NULL) = (\"LastFailedAt\" IS NULL)"
            + " AND (\"LastErrorCode\" IS NULL OR char_length(\"LastErrorCode\") BETWEEN 1 AND 64) AND (\"State\" <> 2 OR \"Attempts\" > 0)"
            // What the reader was shown is recorded with a delivered end only.
            + " AND (\"Answered\" IS NULL) = (\"RunEnding\" IS NULL) AND (\"Answered\" IS NULL OR \"State\" = 1 AND \"RunEnding\" BETWEEN 0 AND 3)"
            + " AND (\"RunFailure\" IS NULL OR \"RunEnding\" = 3 AND char_length(\"RunFailure\") BETWEEN 1 AND 64)"));

        b.HasKey(x => x.RunId);
        b.HasAlternateKey(x => new { x.TenantId, x.RunId });
        // Delivery health reads an installation's latest deliveries.
        b.HasIndex(x => new { x.TenantId, x.InstallationId, x.CreatedAt });
        b.HasIndex(x => x.InboundId).IsUnique();
        b.HasIndex(x => new { x.InstallationId, x.ExternalChannelId, x.ExternalThreadId }).HasFilter("\"State\" = 0");
        // The deletion of a conversation withdraws its open deliveries.
        b.HasIndex(x => new { x.TenantId, x.ConversationId }).HasFilter("\"State\" = 0");

        b.Property(x => x.ExternalChannelId).HasMaxLength(IntegrationConversationIds.MaximumChannelLength);
        b.Property(x => x.ExternalThreadId).HasMaxLength(IntegrationConversationIds.MaximumThreadLength);
        b.Property(x => x.RunFailure).HasMaxLength(64);
        b.Property(x => x.LastErrorCode).HasMaxLength(64);
        b.Property(x => x.Revision).IsConcurrencyToken();
        // Inbound operations open a delivery with SQL that leaves the failure count to its default.
        b.Property(x => x.Attempts).HasDefaultValue(0);
        b.HasLease(IntegrationDeliveryLeases.Source);
        foreach (var immutable in new[]
        {
            nameof(IntegrationDelivery.InstallationId),
            nameof(IntegrationDelivery.InboundId),
            nameof(IntegrationDelivery.ActorId),
            nameof(IntegrationDelivery.ConversationId),
            nameof(IntegrationDelivery.ExternalChannelId),
            nameof(IntegrationDelivery.ExternalThreadId)
        })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => new { x.TenantId, x.InstallationId })
            .HasPrincipalKey(x => new { x.TenantId, x.InstallationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<SlackDelivery> b)
    {
        // A streaming or stopped delivery (state 2 or 4) has its stream message, and a progress delivery (state 3) has its progress
        // message.
        b.ToTable("slack_deliveries", "channels", t => t.HasCheckConstraint("slack_delivery_state",
            "\"State\" BETWEEN 0 AND 4 AND (\"State\" NOT IN (2, 4) OR \"StreamTimestamp\" IS NOT NULL AND \"StreamStartedAt\" IS NOT NULL)"
            + " AND (\"State\" <> 3 OR \"ProgressTimestamp\" IS NOT NULL) AND \"StreamedCharacters\" >= 0 AND \"AnswerMessages\" >= 0 AND \"SessionStatus\" BETWEEN 0 AND 3"
            + " AND char_length(\"RecipientUserId\") BETWEEN 1 AND 64 AND char_length(\"RecipientTeamId\") BETWEEN 1 AND 64"
            + " AND (\"Title\" IS NULL OR char_length(\"Title\") BETWEEN 1 AND 200)"));

        b.HasKey(x => x.RunId);
        b.HasIndex(x => x.TenantId);

        foreach (var length in new[]
        {
            nameof(SlackDelivery.RecipientUserId),
            nameof(SlackDelivery.RecipientTeamId),
            nameof(SlackDelivery.StreamTimestamp),
            nameof(SlackDelivery.ProgressTimestamp)
        })
            b.Property(length).HasMaxLength(64);
        b.Property(x => x.Title).HasMaxLength(200);
        foreach (var immutable in new[] { nameof(SlackDelivery.RecipientUserId), nameof(SlackDelivery.RecipientTeamId) })
            b.Property(immutable).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<IntegrationDelivery>().WithOne().HasForeignKey<SlackDelivery>(x => new { x.TenantId, x.RunId })
            .HasPrincipalKey<IntegrationDelivery>(x => new { x.TenantId, x.RunId }).OnDelete(DeleteBehavior.Cascade);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<IntegrationSession> b)
    {
        // A session has an activation time exactly while it has an active inbound request.
        b.ToTable("integration_sessions", "channels", t => t.HasCheckConstraint("integration_session_identity",
            ConversationIds + " AND (\"ActiveInboundId\" IS NULL) = (\"ActivatedAt\" IS NULL)"));

        b.HasKey(x => new { x.InstallationId, x.ExternalChannelId, x.ExternalThreadId });
        b.HasIndex(x => new { x.TenantId, x.InstallationId });
        b.HasIndex(x => x.ActivatedAt).HasFilter("\"ActiveInboundId\" IS NOT NULL");

        b.Property(x => x.ExternalChannelId).HasMaxLength(IntegrationConversationIds.MaximumChannelLength);
        b.Property(x => x.ExternalThreadId).HasMaxLength(IntegrationConversationIds.MaximumThreadLength);

        b.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => new { x.TenantId, x.InstallationId })
            .HasPrincipalKey(x => new { x.TenantId, x.InstallationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<IntegrationSessionRequest> b)
    {
        b.ToTable("integration_session_requests", "channels", t => t.HasCheckConstraint("integration_session_request_identity",
            ConversationIds));

        b.HasKey(x => x.InboundId);
        b.HasIndex(x => new { x.InstallationId, x.ExternalChannelId, x.ExternalThreadId, x.ReceivedAt });
        b.HasIndex(x => new { x.TenantId, x.InstallationId });

        b.Property(x => x.ExternalChannelId).HasMaxLength(IntegrationConversationIds.MaximumChannelLength);
        b.Property(x => x.ExternalThreadId).HasMaxLength(IntegrationConversationIds.MaximumThreadLength);

        // A session is deleted only once no request waits in it.
        b.HasOne<IntegrationSession>().WithMany().HasForeignKey(x => new { x.InstallationId, x.ExternalChannelId, x.ExternalThreadId })
            .OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<IntegrationSend> b)
    {
        b.ToTable("integration_sends", "channels", t => t.HasCheckConstraint("integration_send_step",
            $"char_length(\"Step\") BETWEEN 1 AND {IntegrationSend.MaximumStepLength}"));
        b.HasKey(x => new { x.OwnerId, x.Step });
        b.HasIndex(x => x.TenantId);
        // Retention deletes claims by age.
        b.HasIndex(x => x.StartedAt);
        b.Property(x => x.Step).HasMaxLength(IntegrationSend.MaximumStepLength);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<IntegrationInboundReply> b)
    {
        b.ToTable("integration_inbound_replies", "channels", t => t.HasCheckConstraint("integration_inbound_reply_reason", "\"Reason\" BETWEEN 0 AND 6"));
        b.HasKey(x => x.InboundId);
        b.HasIndex(x => x.TenantId);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }

    public void Configure(EntityTypeBuilder<IntegrationDeliveryUpload> b)
    {
        b.ToTable("integration_delivery_uploads", "channels", t => t.HasCheckConstraint("integration_delivery_upload_identity",
            "char_length(\"IdempotencyKey\") BETWEEN 1 AND 128 AND (\"ExternalFileId\" IS NULL OR char_length(\"ExternalFileId\") BETWEEN 1 AND 64)"));
        b.HasKey(x => new { x.RunId, x.IdempotencyKey });
        b.Property(x => x.IdempotencyKey).HasMaxLength(128);
        b.Property(x => x.ExternalFileId).HasMaxLength(64);
        b.HasOne<IntegrationDelivery>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId }).OnDelete(DeleteBehavior.Cascade);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
