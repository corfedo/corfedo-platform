using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Audit;
using Corfedo.Ai.Files;
using Corfedo.Ai.Files.Tools;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Context;
using Corfedo.Ai.Profiles;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Schemas;
using Corfedo.Ai.Spending;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;

namespace Corfedo.Ai.Runs;

/// <summary>
/// What a run starts with besides its message: its conversation (none for a message that starts one), the profile, sources, context
/// references and the request's narrowing.
/// </summary>
internal sealed record RunInputs
{
    public required Guid? ConversationId { get; init; }
    public required Guid ProfileId { get; init; }
    public required AiSourceRestriction Sources { get; init; }
    public required IReadOnlyList<MessageContextReference> References { get; init; }
    public AiRunLimits? Limits { get; init; }
    public IReadOnlyList<string>? Tools { get; init; }
    public IReadOnlyList<AiClientTool> ClientTools { get; init; } = [];
    public string? OutputSchema { get; init; }
}

/// <summary>
/// The shared path of starting and retrying a run, inside the caller's transaction after the shared AI configuration lock and then its
/// conversation lock: <see cref="PrepareAsync"/> checks the credential's revocation fence (<see cref="CredentialFence"/>), the profile,
/// spending limits, sources and context references and composes the prompt;
/// <see cref="StartAsync"/> stores the run with its authority, budgets and provenance, the root agent instance, the frozen composition and
/// tools, the first transcript entries (the replay of the conversation's earlier runs, the run context and the message), the first journal
/// event and the audit entry, and commits them in the caller's transaction with the root instance due, which wakes the executors.
/// </summary>
public sealed class RunStarts(CorfedoDbContext db, IApplicationAccess authorization, RunProvenance provenance, RunSources sources,
    RunContextReferences references, AuditLog audit, AuditSource source, ContextLimits limits, ICurrentActor caller, AgentRunWork work)
{

    internal sealed record Prepared
    {
        public required AgentProfile Profile { get; init; }
        public required AgentProfileVersion Version { get; init; }
        public required AgentModelFacts Facts { get; init; }
        public required RunBudgets Budgets { get; init; }
        public required IReadOnlyList<ComposedTool> Tools { get; init; }
        public required IReadOnlyList<(long Id, string Name)>? Selected { get; init; }
        public required AgentRunAuthority Authority { get; init; }
        public required ComposedPrompt Prompt { get; init; }
        // The fresh subagent compositions the run's depth reaches.
        public required IReadOnlyList<SubagentComposition> Subagents { get; init; }
        public required AiOutputChannel Channel { get; init; }
        public string? OutputSchema { get; init; }
    }

    internal sealed record SubagentComposition
    {
        public required AgentComposition Composition { get; init; }
        public required IReadOnlyList<ComposedTool> Tools { get; init; }
        public required ComposedPrompt Prompt { get; init; }
    }

    /// <summary>
    /// The run's composition, or the outcome that prevents the start: <see cref="StartAgentRunOutcome.ProfileUnavailable"/>, also for a
    /// profile other than the client channel's (<see cref="ClientAgents"/>), or <see cref="StartAgentRunOutcome.LimitExceeded"/> with the
    /// spending limit. A client channel whose agent is off is denied.
    /// </summary>
    internal async Task<(Prepared? Run, StartAgentRunOutcome Outcome, AiLimitExceeded? Limit)> PrepareAsync(Guid actor, RunInputs inputs, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (provenance is { CredentialReference: { } credential, CredentialRevision: { } revision })
            await CredentialFence.RequireCurrentAsync(db, caller.TenantId, credential, revision, cancellationToken);
        if (await ClientAgents.RequiredProfileAsync(db, provenance.Origin, cancellationToken) is { } channelProfile && channelProfile != inputs.ProfileId)
            return (null, StartAgentRunOutcome.ProfileUnavailable, null);
        var profile = await (await ProfileAvailability.AvailableAsync(db, actor, cancellationToken))
            .SingleOrDefaultAsync(x => x.ProfileId == inputs.ProfileId, cancellationToken);
        if (profile is null) return (null, StartAgentRunOutcome.ProfileUnavailable, null);
        var version = await db.AgentProfileVersions.AsNoTracking()
            .SingleAsync(x => x.ProfileId == profile.ProfileId && x.Version == profile.CurrentVersion, cancellationToken);
        var connection = await db.AiProviderConnections.AsNoTracking().SingleAsync(x => x.ProviderConnectionId == version.ProviderConnectionId, cancellationToken);
        if (!connection.Enabled) throw new OperationFailure(FailureCode.Conflict, "The profile's provider connection is disabled.");

        var budgets = RunBudgets.For(version.Settings, inputs.Limits);
        var hasFiles = inputs.ConversationId is { } conversation
            && await db.WorkspaceFiles.AnyAsync(x => x.TenantId == caller.TenantId && x.ConversationId == conversation, cancellationToken);
        // Authority: the starting invocation's delegated permissions intersected with the profile's tool permissions.
        IReadOnlyList<ComposedTool> tools = [.. RunTools.Select(version.Settings.Tools, inputs.Tools, authorization.Delegates,
            budgets.MaximumDepth > 0 && budgets.MaximumFanOut > 0, hasFiles), .. RunTools.Client(inputs.ClientTools)];
        var delegates = tools.Any(x => x.Declaration.Name == CoreTools.Delegate);
        var limitsEnabled = await SpendingLimits.EnabledAsync(db, cancellationToken);
        if (limitsEnabled || budgets.CostCap is not null)
            await ModelPricing.RequirePricedAsync(db, version.ProviderConnectionId, ModelPricing.Models(version.Model, version.SubagentModel, delegates),
                cancellationToken);
        var month = SpendingLimits.Month(now);
        if (limitsEnabled && await SpendingLimits.ReachedAsync(db, actor, month, cancellationToken) is { } scope)
            return (null, StartAgentRunOutcome.LimitExceeded, new() { Scope = scope, ResetsAt = SpendingLimits.ResetsAt(month) });

        var selected = await sources.ResolveAsync(actor, inputs.Sources, cancellationToken);
        await references.CheckAsync(actor, inputs.ConversationId, inputs.References, selected, inputs.Sources.Mode, cancellationToken);
        var repositoryPermissions = RunTools.Permissions(tools, authorization.Delegates);
        var authority = new AgentRunAuthority
        {
            RepositoryPermissions = (long)repositoryPermissions, TenantPermissions = 0,
            AllRepositories = selected is null, RepositoryIds = selected?.Select(x => x.Id).ToArray() ?? []
        };
        if (inputs.OutputSchema is { } outputSchema) using (RunSchema.Compile(outputSchema, "The output schema")) { }
        var channel = PromptComposer.OutputChannel(provenance.Origin, provenance.ClientName);
        var instructions = await db.AiTenantSettings.AsNoTracking().Select(x => x.Instructions).SingleOrDefaultAsync(cancellationToken);
        var main = new CompositionInputs
        {
            Channel = channel, Tools = tools, OutputSchema = inputs.OutputSchema, TenantInstructions = instructions, ProfileInstructions = version.Instructions
        };
        var prompt = PromptComposer.Compose(main);
        // A fresh subagent below the maximum depth may delegate further; one at the maximum depth may not.
        AgentComposition[] reached = !delegates ? []
            : budgets.MaximumDepth > 1 ? [AgentComposition.Subagent, AgentComposition.LastLevelSubagent] : [AgentComposition.LastLevelSubagent];
        SubagentComposition[] subagents = [.. reached.Select(composition =>
        {
            var subagentTools = RunTools.Subagent(tools, composition);
            return new SubagentComposition
            {
                Composition = composition, Tools = subagentTools,
                Prompt = PromptComposer.Compose(main with { Tools = subagentTools, Subagent = true })
            };
        })];
        return (new()
        {
            Profile = profile, Version = version, Facts = await ModelLimits.FindAsync(db, connection.ProviderConnectionId, version.Model, cancellationToken), Budgets = budgets, Tools = tools,
            Selected = selected, Authority = authority, Prompt = prompt, Subagents = subagents, Channel = channel, OutputSchema = inputs.OutputSchema
        }, StartAgentRunOutcome.Started, null);
    }

    /// <summary>
    /// Stores and commits the run of <paramref name="message"/>. The root starts with the replay of the conversation's runs of messages before
    /// it, within the history watermarks of its context threshold, then the run context and the message text.
    /// </summary>
    internal async Task<AgentRun> StartAsync(Prepared prepared, ConversationMessage message, DateTimeOffset? previousMessage, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (tenant, actor, version) = (message.TenantId, message.AuthorActorId, prepared.Version);
        var run = new AgentRun
        {
            Id = Guid.NewGuid(), TenantId = tenant, ConversationId = message.ConversationId, MessageId = message.MessageId, EffectiveActorId = actor,
            ProfileId = prepared.Profile.ProfileId, ProfileVersion = version.Version, ProviderConnectionId = version.ProviderConnectionId, Model = version.Model,
            SubagentModel = prepared.Subagents.Count > 0 ? version.SubagentModel : null, Authority = prepared.Authority, ModelCallBudget = prepared.Budgets.ModelCallBudget,
            ToolCallsPerResponse = prepared.Budgets.ToolCallsPerResponse, ScriptCallsPerRun = prepared.Budgets.ScriptCallsPerRun,
            OutputTokensPerCall = prepared.Budgets.OutputTokensPerCall,
            MaximumDepth = prepared.Budgets.MaximumDepth, MaximumFanOut = prepared.Budgets.MaximumFanOut,
            ContextThresholdPercent = version.Settings.ContextThresholdPercent, Deadline = now.AddSeconds(prepared.Budgets.DeadlineSeconds),
            CostCap = prepared.Budgets.CostCap, FinalCallsReserved = 1, LastEventSequence = 1, CreatedAt = now
        };
        provenance.Record(run);
        db.AgentRuns.Add(run);
        var root = new AgentInstance
        {
            AgentInstanceId = Guid.NewGuid(), TenantId = tenant, RunId = run.Id, Mode = AgentInstanceMode.Fresh, State = AgentInstanceState.Runnable,
            Model = version.Model, Deadline = run.Deadline, FinalCallReserved = true, CreatedAt = now
        };
        db.AgentInstances.Add(root);

        db.AgentRunCompositions.Add(new()
        {
            RunId = run.Id, TenantId = tenant, OutputChannel = prepared.Channel, OutputSchema = prepared.OutputSchema, CreatedAt = now
        });
        await RunPrompts.StoreAsync(db, tenant, run.Id, AgentComposition.Main, prepared.Prompt, now, cancellationToken);
        await RunTools.StoreAsync(db, tenant, run.Id, AgentComposition.Main, prepared.Tools, now, cancellationToken);
        foreach (var subagent in prepared.Subagents)
        {
            await RunPrompts.StoreAsync(db, tenant, run.Id, subagent.Composition, subagent.Prompt, now, cancellationToken);
            await RunTools.StoreAsync(db, tenant, run.Id, subagent.Composition, subagent.Tools, now, cancellationToken);
        }

        var ordinal = 0;
        if (previousMessage is not null)
        {
            var threshold = limits.Threshold(prepared.Facts.ContextWindow, run.ContextThresholdPercent,
                Math.Min(run.OutputTokensPerCall, prepared.Facts.MaximumOutputTokens));
            var budget = new ReplayBudget { High = threshold * limits.HistoryHighPercent / 100, Low = threshold * limits.HistoryLowPercent / 100 };
            var offered = prepared.Tools.Select(x => x.Declaration.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var entry in await ConversationReplay.BuildAsync(db, message.ConversationId, message.Ordinal, offered, budget, cancellationToken))
            {
                (entry.TenantId, entry.RunId, entry.AgentInstanceId, entry.Ordinal, entry.CreatedAt) = (tenant, run.Id, root.AgentInstanceId, ++ordinal, now);
                db.AgentTranscript.Add(entry);
            }
        }
        var referenced = await CanonicalNames.ReadAsync(db, message.ContextReferences.Where(x => x.RepositoryId is not null).Select(x => x.RepositoryId!.Value),
            cancellationToken);
        var files = prepared.Tools.Any(x => x.Declaration.Name == FileTools.List)
            ? await ConversationFiles.ListAsync(db, tenant, message.ConversationId, null, 0, RunContextNote.MaximumListedFiles, cancellationToken)
            : ([], 0);
        var note = RunContextNote.Render(now, previousMessage, prepared.Selected, message.ContextReferences, referenced, files.Files, files.Total);
        db.AgentTranscript.Add(new TranscriptRuntimeNote { TenantId = tenant, RunId = run.Id, AgentInstanceId = root.AgentInstanceId, Ordinal = ++ordinal, Text = note, CreatedAt = now });
        db.AgentTranscript.Add(new TranscriptUserInput { TenantId = tenant, RunId = run.Id, AgentInstanceId = root.AgentInstanceId, Ordinal = ++ordinal, Text = message.Text, CreatedAt = now });
        db.AgentStreamEvents.Add(new()
        {
            TenantId = tenant, RunId = run.Id, Sequence = 1, ExecutionVersion = 0, Payload = new RunStateChangedEvent { Status = AgentRunStatus.Queued }, CreatedAt = now
        });
        audit.Append(db, source, AuditActions.AiRunStarted.For(AuditRef.Run(run.Id), new() { ProfileVersion = version.Version })
            .With(AuditReferenceRole.Profile, ProfileViews.Subject(prepared.Profile)).WithTime(now));
        // Readers wake on commit; the signal carries no output.
        await work.WakeReadersAsync(db, run.Id, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await work.ScheduleAsync(db, root.AgentInstanceId, Due.Now, cancellationToken);
        await db.Database.CommitTransactionAsync(cancellationToken);
        return run;
    }

    /// <summary>Whether a run of the conversation is in progress; one runs at a time.</summary>
    internal Task<bool> BusyAsync(Guid conversation, CancellationToken cancellationToken) =>
        db.AgentRuns.AnyAsync(x => x.ConversationId == conversation && x.Outcome == null, cancellationToken);
}
