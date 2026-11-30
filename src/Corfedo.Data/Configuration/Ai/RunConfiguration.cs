using Corfedo.Work;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Ai;

public sealed class RunConfiguration : IEntityTypeConfiguration<AgentRun>, IEntityTypeConfiguration<AgentInstance>,
    IEntityTypeConfiguration<AgentInstanceAttempt>, IEntityTypeConfiguration<ModelCall>, IEntityTypeConfiguration<ToolInvocation>,
    IEntityTypeConfiguration<AgentWait>, IEntityTypeConfiguration<SubagentWait>, IEntityTypeConfiguration<ClientToolWait>,
    IEntityTypeConfiguration<ConversationEvidence>, IEntityTypeConfiguration<EvidenceOccurrence>, IEntityTypeConfiguration<EvidenceCitation>
{
    private const int Money = AiSettingsConfiguration.MoneyPrecision, Scale = AiSettingsConfiguration.MoneyScale;

    public void Configure(EntityTypeBuilder<AgentRun> b)
    {
        b.ToTable("runs", "ai", t =>
        {
            // Budgets and limits captured at admission are in range, and the agent tree is at most three levels deep.
            t.HasCheckConstraint("run_budgets", "\"ModelCallBudget\" > 0 AND \"ToolCallsPerResponse\" > 0 AND \"ScriptCallsPerRun\" >= 0 AND \"OutputTokensPerCall\" > 0"
                + " AND \"MaximumDepth\" BETWEEN 0 AND 3 AND \"MaximumFanOut\" >= 0 AND \"ContextThresholdPercent\" BETWEEN 1 AND 100 AND (\"CostCap\" IS NULL OR \"CostCap\" >= 0)");

            // Admitted and reserved model calls never exceed the budget, and the replay floor stays within the event journal.
            t.HasCheckConstraint("run_counters", "\"ModelCallsAdmitted\" >= 0 AND \"FinalCallsReserved\" >= 0"
                + " AND \"ModelCallsAdmitted\" + \"FinalCallsReserved\" <= \"ModelCallBudget\" AND \"ScriptCallsUsed\" BETWEEN 0 AND \"ScriptCallsPerRun\" AND \"CostCommitted\" >= 0 AND \"CostReserved\" >= 0"
                + " AND \"LastEventSequence\" >= 0 AND \"ReplayFloor\" BETWEEN 0 AND \"LastEventSequence\" AND \"StateRevision\" > 0");

            // Origin is one of the AgentRunOrigin values; a run has an outcome exactly when it has completed.
            t.HasCheckConstraint("run_outcome", "\"Origin\" IN (1, 2, 3, 4, 6) AND (\"Outcome\" IS NULL OR \"Outcome\" BETWEEN 0 AND 10)"
                + " AND (\"Outcome\" IS NULL) = (\"CompletedAt\" IS NULL)");

            // A credential revision is recorded only together with the credential that started the run.
            t.HasCheckConstraint("run_credential_revision", "\"CredentialRevision\" IS NULL OR (\"CredentialRevision\" >= 0 AND \"CredentialReference\" IS NOT NULL)");
        });

        b.HasKey(x => x.Id);
        b.HasAlternateKey(x => new { x.TenantId, x.Id });
        b.HasAlternateKey(x => new { x.TenantId, x.ConversationId, x.Id });

        b.Property(x => x.Model).HasMaxLength(200);
        b.Property(x => x.SubagentModel).HasMaxLength(200);
        b.Property(x => x.UserAgent).HasMaxLength(512);
        b.Property(x => x.ClientName).HasMaxLength(128);
        b.Property(x => x.ClientVersion).HasMaxLength(64);
        b.Property(x => x.NetworkAddress).HasMaxLength(64);
        b.Property(x => x.FailureCategory).HasMaxLength(64);
        b.Property(x => x.CostCap).HasPrecision(Money, Scale);
        b.Property(x => x.CostCommitted).HasPrecision(Money, Scale);
        b.Property(x => x.CostReserved).HasPrecision(Money, Scale);
        b.ComplexProperty(x => x.Authority, s =>
        {
            s.ToJson();
            s.HasPropertyAnnotation(PersistencePolicy.Immutable, true);
        });

        // Settings and request metadata captured when the run is admitted.
        foreach (var captured in new[]
        {
            nameof(AgentRun.ConversationId),
            nameof(AgentRun.MessageId),
            nameof(AgentRun.EffectiveActorId),
            nameof(AgentRun.ProfileId),
            nameof(AgentRun.ProfileVersion),
            nameof(AgentRun.ProviderConnectionId),
            nameof(AgentRun.Model),
            nameof(AgentRun.SubagentModel),
            nameof(AgentRun.Origin),
            nameof(AgentRun.CredentialReference),
            nameof(AgentRun.CredentialRevision),
            nameof(AgentRun.ContinuityId),
            nameof(AgentRun.CorrelationId),
            nameof(AgentRun.UserAgent),
            nameof(AgentRun.ClientName),
            nameof(AgentRun.ClientVersion),
            nameof(AgentRun.NetworkAddress),
            nameof(AgentRun.ModelCallBudget),
            nameof(AgentRun.ToolCallsPerResponse),
            nameof(AgentRun.ScriptCallsPerRun),
            nameof(AgentRun.OutputTokensPerCall),
            nameof(AgentRun.MaximumDepth),
            nameof(AgentRun.MaximumFanOut),
            nameof(AgentRun.ContextThresholdPercent),
            nameof(AgentRun.Deadline),
            nameof(AgentRun.CostCap),
            nameof(AgentRun.CreatedAt)
        })
            b.Property(captured).HasAnnotation(PersistencePolicy.Immutable, true);

        b.Property(x => x.StateRevision).IsConcurrencyToken();

        b.HasIndex(x => new { x.TenantId, x.ConversationId, x.CreatedAt });
        // Run lists of the tenant and of one actor, newest first.
        b.HasIndex(x => new { x.TenantId, x.CreatedAt, x.Id }).IsDescending(false, true, true);
        b.HasIndex(x => new { x.TenantId, x.EffectiveActorId, x.CreatedAt, x.Id }).IsDescending(false, false, true, true);
        // A conversation has at most one nonterminal run.
        b.HasIndex(x => new { x.TenantId, x.ConversationId }).IsUnique().HasFilter("\"Outcome\" IS NULL").HasDatabaseName("IX_runs_active");
        b.HasIndex(x => new { x.TenantId, x.MessageId });
        // Explicit revocation of a credential cancels the nonterminal runs it started; the recovery sweep finds expired deadlines.
        b.HasIndex(x => x.CredentialReference).HasFilter("\"Outcome\" IS NULL");
        b.HasIndex(x => x.Deadline).HasFilter("\"Outcome\" IS NULL");
        // Audit retention clears the request metadata of old runs; the index holds only the runs that still carry it.
        b.HasIndex(x => x.CreatedAt)
            .HasFilter("\"NetworkAddress\" IS NOT NULL OR \"UserAgent\" IS NOT NULL")
            .HasDatabaseName("IX_runs_request_metadata");

        b.HasOne<ConversationMessage>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.MessageId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.MessageId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.EffectiveActorId })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentProfileVersion>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProfileId, x.ProfileVersion })
            .HasPrincipalKey(x => new { x.TenantId, x.ProfileId, x.Version }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AiProviderConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProviderConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProviderConnectionId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AgentInstance> b)
    {
        // Only nested instances (depth above 0) have a parent invocation and parent instance, and only they may use a
        // composition other than 0.
        b.ToTable("agent_instances", "ai", t =>
            t.HasCheckConstraint("agent_instance_state", "\"Mode\" BETWEEN 0 AND 1 AND \"State\" BETWEEN 0 AND 6 AND \"Depth\" BETWEEN 0 AND 3"
                + " AND \"ConsecutiveRecoveries\" >= 0 AND (\"Depth\" = 0) = (\"ParentInvocationId\" IS NULL)"
                + " AND (\"ParentInvocationId\" IS NULL) = (\"ParentInstanceId\" IS NULL)"
                + " AND \"Composition\" BETWEEN 0 AND 2 AND (\"Depth\" > 0 OR \"Composition\" = 0)"));

        b.HasKey(x => x.AgentInstanceId);
        b.HasAlternateKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId });

        b.Property(x => x.Model).HasMaxLength(200);
        b.Property(x => x.FailureCategory).HasMaxLength(64);
        foreach (var captured in new[]
        {
            nameof(AgentInstance.RunId),
            nameof(AgentInstance.ParentInvocationId),
            nameof(AgentInstance.ParentInstanceId),
            nameof(AgentInstance.Depth),
            nameof(AgentInstance.Mode),
            nameof(AgentInstance.Composition),
            nameof(AgentInstance.Model),
            nameof(AgentInstance.CreatedAt)
        })
            b.Property(captured).HasAnnotation(PersistencePolicy.Immutable, true);

        // A run has one root instance.
        b.HasIndex(x => x.RunId).IsUnique().HasFilter("\"ParentInvocationId\" IS NULL").HasDatabaseName("IX_agent_instances_root");
        b.HasLease(AgentInstanceLeases.Source);

        b.HasOne<AgentRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId })
            .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentInstance>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.ParentInstanceId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ToolInvocation>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.ParentInvocationId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AgentInstanceAttempt> b)
    {
        // An attempt has an outcome exactly when it has ended.
        b.ToTable("attempts", "ai", t => t.HasCheckConstraint("attempt_identity",
            "\"AttemptNumber\" > 0 AND \"ExecutionVersion\" > 0 AND \"ToolCallCount\" >= 0 AND (\"Outcome\" IS NULL OR \"Outcome\" BETWEEN 0 AND 4)"
            + " AND (\"Outcome\" IS NULL) = (\"EndedAt\" IS NULL)"));

        b.HasKey(x => new { x.AgentInstanceId, x.AttemptNumber });
        b.HasAlternateKey(x => new { x.TenantId, x.AgentInstanceId, x.AttemptNumber });
        b.HasIndex(x => new { x.AgentInstanceId, x.ExecutionVersion }).IsUnique();

        b.Property(x => x.FailureCategory).HasMaxLength(64);
        foreach (var captured in new[]
        {
            nameof(AgentInstanceAttempt.RunId),
            nameof(AgentInstanceAttempt.ExecutionVersion),
            nameof(AgentInstanceAttempt.ExecutorId),
            nameof(AgentInstanceAttempt.StartedAt)
        })
            b.Property(captured).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<AgentInstance>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ModelCall> b)
    {
        b.ToTable("model_calls", "ai", t =>
        {
            // A call is settled exactly when it leaves state 0, and a final cost always names its source.
            t.HasCheckConstraint("model_call_state", "\"StepNumber\" > 0 AND \"Kind\" BETWEEN 0 AND 2 AND \"State\" BETWEEN 0 AND 2 AND \"CostEstimate\" >= 0"
                + " AND (\"State\" = 0) = (\"SettledAt\" IS NULL) AND (\"Cost\" IS NULL OR \"Cost\" >= 0) AND (\"Cost\" IS NULL) = (\"CostSource\" IS NULL)");

            // Reported token counts are never negative; a missing count passes.
            t.HasCheckConstraint("model_call_usage", "coalesce(\"InputTokens\", 0) >= 0 AND coalesce(\"OutputTokens\", 0) >= 0"
                + " AND coalesce(\"CacheReadTokens\", 0) >= 0 AND coalesce(\"CacheWriteTokens\", 0) >= 0 AND coalesce(\"ReasoningTokens\", 0) >= 0");
        });

        b.HasKey(x => x.CallId);

        b.Property(x => x.Model).HasMaxLength(200);
        b.Property(x => x.CostEstimate).HasPrecision(Money, Scale);
        b.Property(x => x.Cost).HasPrecision(Money, Scale);
        foreach (var captured in new[]
        {
            nameof(ModelCall.RunId),
            nameof(ModelCall.AgentInstanceId),
            nameof(ModelCall.AttemptNumber),
            nameof(ModelCall.ExecutionVersion),
            nameof(ModelCall.StepNumber),
            nameof(ModelCall.Kind),
            nameof(ModelCall.ProviderConnectionId),
            nameof(ModelCall.Model),
            nameof(ModelCall.CostEstimate),
            nameof(ModelCall.AdmittedAt)
        })
            b.Property(captured).HasAnnotation(PersistencePolicy.Immutable, true);

        // Unsettled calls of an instance.
        b.HasIndex(x => new { x.RunId, x.AgentInstanceId }).HasFilter("\"State\" = 0");

        b.HasOne<AgentInstanceAttempt>().WithMany().HasForeignKey(x => new { x.TenantId, x.AgentInstanceId, x.AttemptNumber })
            .HasPrincipalKey(x => new { x.TenantId, x.AgentInstanceId, x.AttemptNumber }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentInstance>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AiProviderConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProviderConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ProviderConnectionId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ToolInvocation> b)
    {
        // An invocation is completed exactly when it leaves state 0.
        b.ToTable("tool_invocations", "ai", t => t.HasCheckConstraint("tool_invocation_state",
            "\"Kind\" BETWEEN 0 AND 2 AND \"State\" BETWEEN 0 AND 2 AND \"StepNumber\" > 0 AND \"Ordinal\" >= 0 AND (\"ResultCount\" IS NULL OR \"ResultCount\" >= 0)"
            + " AND (\"State\" = 0) = (\"CompletedAt\" IS NULL)"));

        b.HasKey(x => x.ToolInvocationId);
        b.HasAlternateKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId });
        b.HasAlternateKey(x => new { x.TenantId, x.ToolInvocationId });
        b.HasIndex(x => new { x.AgentInstanceId, x.StepNumber, x.Ordinal }).IsUnique();

        b.Property(x => x.Name).HasMaxLength(64);
        b.Property(x => x.ErrorCode).HasMaxLength(64);
        foreach (var captured in new[]
        {
            nameof(ToolInvocation.RunId),
            nameof(ToolInvocation.AgentInstanceId),
            nameof(ToolInvocation.ParentInvocationId),
            nameof(ToolInvocation.StepNumber),
            nameof(ToolInvocation.Ordinal),
            nameof(ToolInvocation.Name),
            nameof(ToolInvocation.Kind),
            nameof(ToolInvocation.StartedAt)
        })
            b.Property(captured).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<AgentInstance>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ToolInvocation>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.ParentInvocationId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AgentWait> b)
    {
        // A wait in state 0 is open; a resolved wait has an outcome and a resolution time.
        b.ToTable("waits", "ai", t => t.HasCheckConstraint("wait_state",
            "\"State\" BETWEEN 0 AND 1 AND (\"State\" = 0) = (\"Outcome\" IS NULL) AND (\"State\" = 0) = (\"ResolvedAt\" IS NULL)"
            + " AND (\"Outcome\" IS NULL OR \"Outcome\" BETWEEN 0 AND 3)"));

        b.HasKey(x => x.WaitId);
        b.HasDiscriminator<short>("Kind").HasValue<SubagentWait>(0).HasValue<ClientToolWait>(1);

        b.HasIndex(x => x.ToolInvocationId).IsUnique();
        b.HasIndex(x => x.Deadline).HasFilter("\"State\" = 0");
        b.HasIndex(x => new { x.AgentInstanceId, x.State });

        foreach (var captured in new[]
        {
            nameof(AgentWait.RunId),
            nameof(AgentWait.AgentInstanceId),
            nameof(AgentWait.ToolInvocationId),
            nameof(AgentWait.Deadline),
            nameof(AgentWait.CreatedAt)
        })
            b.Property(captured).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<AgentInstance>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ToolInvocation>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<SubagentWait> b)
    {
        b.Property(x => x.ChildInstanceId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Classify(PersistenceClassification.TenantOwned);
        b.HasOne<AgentInstance>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.ChildInstanceId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.AgentInstanceId }).OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<ClientToolWait> b)
    {
        b.Property(x => x.Result).HasMaxLength(64 * 1024);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ConversationEvidence> b)
    {
        // Repositories, files and directories belong to a repository; a file and a directory have a path. An advisory has only its ID; a
        // finding has its repository and number.
        b.ToTable("evidence", "ai", t => t.HasCheckConstraint("evidence_identity",
            "\"Ordinal\" > 0 AND \"Kind\" IN (0, 1, 3, 8, 9) AND (\"Kind\" = 9) = (\"RepositoryId\" IS NULL) AND (\"RepositoryId\" IS NULL OR \"RepositoryId\" > 0)"
            + " AND (\"Kind\" IN (1, 3)) = (\"Path\" IS NOT NULL) AND (\"Kind\" IN (1, 3) OR \"Revision\" IS NULL)"
            + " AND (\"Kind\" = 9) = (\"Advisory\" IS NOT NULL) AND (\"Kind\" = 8) = (\"FindingId\" IS NOT NULL) AND (\"FindingId\" IS NULL OR \"FindingId\" > 0)"
            + " AND (\"LineCount\" IS NULL OR (\"Kind\" = 1 AND \"LineCount\" >= 0))"));

        b.HasKey(x => new { x.ConversationId, x.Ordinal });
        b.HasAlternateKey(x => new { x.TenantId, x.ConversationId, x.Ordinal });
        // One key per thing in a conversation.
        b.HasIndex(x => new { x.ConversationId, x.Kind, x.RepositoryId, x.Revision, x.Path, x.Advisory, x.FindingId })
            .IsUnique()
            .AreNullsDistinct(false);

        b.Property(x => x.Revision).HasMaxLength(64);
        b.Property(x => x.Path).HasMaxLength(1024);
        b.Property(x => x.Advisory).HasMaxLength(128);
        foreach (var captured in new[]
        {
            nameof(ConversationEvidence.Kind),
            nameof(ConversationEvidence.RepositoryId),
            nameof(ConversationEvidence.Revision),
            nameof(ConversationEvidence.Path),
            nameof(ConversationEvidence.Advisory),
            nameof(ConversationEvidence.FindingId)
        })
            b.Property(captured).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<Conversation>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<EvidenceOccurrence> b)
    {
        b.ToTable("evidence_occurrences", "ai", t => t.HasCheckConstraint("evidence_occurrence_rank", "\"Rank\" >= 0"));
        b.HasKey(x => new { x.ToolInvocationId, x.Ordinal });

        b.ComplexCollection(x => x.Lines, c =>
        {
            c.ToJson();
            c.HasPropertyAnnotation(PersistencePolicy.Immutable, true);
        });
        foreach (var captured in new[]
        {
            nameof(EvidenceOccurrence.ConversationId),
            nameof(EvidenceOccurrence.RunId),
            nameof(EvidenceOccurrence.Rank)
        })
            b.Property(captured).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<ConversationEvidence>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.Ordinal })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.Ordinal }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.RunId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ToolInvocation>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId })
            .HasPrincipalKey(x => new { x.TenantId, x.RunId, x.ToolInvocationId }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<EvidenceCitation> b)
    {
        // A citation has either both line bounds, with the end at or after the start, or neither.
        b.ToTable("evidence_citations", "ai", t => t.HasCheckConstraint("evidence_citation_lines",
            "\"Number\" >= 0 AND (\"StartLine\" IS NULL) = (\"EndLine\" IS NULL) AND (\"StartLine\" IS NULL OR (\"StartLine\" > 0 AND \"EndLine\" >= \"StartLine\"))"));

        b.HasKey(x => new { x.RunId, x.Number });
        foreach (var captured in new[]
        {
            nameof(EvidenceCitation.ConversationId),
            nameof(EvidenceCitation.Ordinal),
            nameof(EvidenceCitation.StartLine),
            nameof(EvidenceCitation.EndLine)
        })
            b.Property(captured).HasAnnotation(PersistencePolicy.Immutable, true);

        b.HasOne<ConversationEvidence>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.Ordinal })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.Ordinal }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AgentRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConversationId, x.RunId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConversationId, x.Id }).OnDelete(DeleteBehavior.Restrict);

        b.Classify(PersistenceClassification.TenantOwned);
    }
}
