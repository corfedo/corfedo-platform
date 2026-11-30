using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<AiProviderConnection> AiProviderConnections => Set<AiProviderConnection>();
    public DbSet<AiModelPrice> AiModelPrices => Set<AiModelPrice>();
    public DbSet<AiModelLimit> AiModelLimits => Set<AiModelLimit>();
    public DbSet<AgentProfile> AgentProfiles => Set<AgentProfile>();
    public DbSet<AgentProfileVersion> AgentProfileVersions => Set<AgentProfileVersion>();
    public DbSet<AgentProfileGroup> AgentProfileGroups => Set<AgentProfileGroup>();
    public DbSet<AiTenantSettings> AiTenantSettings => Set<AiTenantSettings>();
    public DbSet<AiActorSpendingLimit> AiActorSpendingLimits => Set<AiActorSpendingLimit>();
    public DbSet<AiTenantMonthlySpend> AiTenantMonthlySpend => Set<AiTenantMonthlySpend>();
    public DbSet<AiActorMonthlySpend> AiActorMonthlySpend => Set<AiActorMonthlySpend>();
    public DbSet<RevokedCredential> RevokedCredentials => Set<RevokedCredential>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<WorkspaceFile> WorkspaceFiles => Set<WorkspaceFile>();
    public DbSet<FileCitation> FileCitations => Set<FileCitation>();
    public DbSet<AgentArtifact> AgentArtifacts => Set<AgentArtifact>();
    public DbSet<AgentRun> AgentRuns => Set<AgentRun>();
    public DbSet<AgentInstance> AgentInstances => Set<AgentInstance>();
    public DbSet<AgentInstanceAttempt> AgentInstanceAttempts => Set<AgentInstanceAttempt>();
    public DbSet<ModelCall> ModelCalls => Set<ModelCall>();
    public DbSet<ToolInvocation> ToolInvocations => Set<ToolInvocation>();
    public DbSet<AgentWait> AgentWaits => Set<AgentWait>();
    public DbSet<ConversationEvidence> ConversationEvidence => Set<ConversationEvidence>();
    public DbSet<EvidenceOccurrence> EvidenceOccurrences => Set<EvidenceOccurrence>();
    public DbSet<EvidenceCitation> EvidenceCitations => Set<EvidenceCitation>();
    public DbSet<AgentTranscriptEntry> AgentTranscript => Set<AgentTranscriptEntry>();
    public DbSet<AgentStreamEvent> AgentStreamEvents => Set<AgentStreamEvent>();
    public DbSet<AgentRunComposition> AgentRunCompositions => Set<AgentRunComposition>();
    public DbSet<AiToolDefinition> AiToolDefinitions => Set<AiToolDefinition>();
    public DbSet<AgentRunTool> AgentRunTools => Set<AgentRunTool>();
    public DbSet<AiPromptDefinition> AiPromptDefinitions => Set<AiPromptDefinition>();
    public DbSet<AgentRunPrompt> AgentRunPrompts => Set<AgentRunPrompt>();

    private void ApplyAiFilters(ModelBuilder model)
    {
        model.Entity<AiProviderConnection>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AiModelPrice>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AiModelLimit>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentProfile>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentProfileVersion>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentProfileGroup>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AiTenantSettings>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AiActorSpendingLimit>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AiTenantMonthlySpend>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AiActorMonthlySpend>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<RevokedCredential>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<Conversation>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ConversationMessage>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<Workspace>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<WorkspaceFile>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<FileCitation>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentArtifact>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentRun>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentInstance>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentInstanceAttempt>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ModelCall>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ToolInvocation>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentWait>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ConversationEvidence>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<EvidenceOccurrence>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<EvidenceCitation>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentTranscriptEntry>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentStreamEvent>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentRunComposition>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AiToolDefinition>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentRunTool>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AiPromptDefinition>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AgentRunPrompt>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
    }
}
