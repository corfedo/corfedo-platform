using System.Globalization;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Conversations;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Ids = Corfedo.Ai.Traces.GetAgentRunTraceHandler.Ids;

namespace Corfedo.Ai.Traces;

/// <summary>
/// One trace node's Content: for the run and an agent, the context the agent started with (a fork's copy of its parent's transcript, its task,
/// or the root agent's earlier turns, run context and message); for a model call that committed a step, the step's entries; for a tool call, its
/// call and result entries and evidence; for a client tool wait, the result the caller supplied. The run node also returns its composition: the
/// section IDs at Structure, the message, output schema and client tools with Content, and the system prompt with System prompt. An agent, and
/// a delegate call with its subagent, return that agent's composition and its prompt's section IDs at Structure and its system prompt with
/// System prompt.
/// </summary>
public sealed class GetAgentTraceNodeHandler(CorfedoDbContext db, AgentTraceAccess traces, IApplicationAccess access)
    : IOperationHandler<GetAgentTraceNodeRequest, GetAgentTraceNodeResponse>
{
    public async ValueTask<GetAgentTraceNodeResponse> Handle(GetAgentTraceNodeRequest request, CancellationToken cancellationToken)
    {
        var (traced, granted) = await TraceRuns.FindAsync(db, traces, request.RunId, request.Scope, cancellationToken);
        var run = traced.Run;
        var levels = granted.Levels;
        var content = (levels & AgentTraceLevels.Content) != 0;
        var node = Parse(request.NodeId);
        IReadOnlyList<AiTraceEntry>? entries = null;
        IReadOnlyList<AiRunEvidence>? evidence = null;
        string? waitResult = null;
        AiTraceRunInputs? inputs = null;
        AiTraceAgentComposition? agent = null;
        var disclosed = AgentTraceLevels.None;

        switch (node.Kind)
        {
            case AiTraceNodeKind.Run:
                inputs = await InputsAsync(run, levels, cancellationToken);
                if (content)
                {
                    var root = await db.AgentInstances.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.RunId == run.Id && x.ParentInvocationId == null)
                        .Select(x => (Guid?)x.AgentInstanceId).SingleOrDefaultAsync(cancellationToken);
                    entries = root is { } id ? await StartAsync(id, cancellationToken) : [];
                }
                disclosed = levels & AgentTraceLevels.SystemPrompt;
                break;
            case AiTraceNodeKind.Agent:
                await RequireAsync(db.AgentInstances.AnyAsync(x => x.TenantId == run.TenantId && x.RunId == run.Id && x.AgentInstanceId == node.Id, cancellationToken));
                if (content) entries = await StartAsync(node.Id, cancellationToken);
                agent = await CompositionAsync(run, node.Id, levels, cancellationToken);
                break;
            case AiTraceNodeKind.Attempt:
                await RequireAsync(db.AgentInstanceAttempts.AnyAsync(x => x.TenantId == run.TenantId && x.RunId == run.Id && x.AgentInstanceId == node.Id
                    && x.AttemptNumber == node.Number, cancellationToken));
                break;
            case AiTraceNodeKind.ModelCall:
                var call = await db.ModelCalls.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.RunId == run.Id && x.CallId == node.Id)
                    .SingleOrDefaultAsync(cancellationToken) ?? throw Missing();
                // The step's entries belong to its last settled call; calls interrupted or in progress have none.
                var owner = await db.ModelCalls.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.AgentInstanceId == call.AgentInstanceId
                    && x.StepNumber == call.StepNumber && x.State == ModelCallState.Settled).OrderByDescending(x => x.AdmittedAt).Select(x => (Guid?)x.CallId)
                    .FirstOrDefaultAsync(cancellationToken);
                if (content && owner == call.CallId)
                {
                    var task = await TaskOrdinalAsync(call.AgentInstanceId, cancellationToken);
                    entries = [.. (await Entries(call.AgentInstanceId, task).Where(x => x.StepNumber == call.StepNumber).ToListAsync(cancellationToken)).Select(Entry)];
                }
                else if (content) entries = [];
                break;
            case AiTraceNodeKind.Tool:
                var tool = await db.ToolInvocations.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.RunId == run.Id && x.ToolInvocationId == node.Id)
                    .SingleOrDefaultAsync(cancellationToken) ?? throw Missing();
                if (content)
                {
                    var rows = await db.AgentTranscript.AsNoTracking().Where(x => x.AgentInstanceId == tool.AgentInstanceId
                        && ((x is TranscriptToolCall && ((TranscriptToolCall)x).ToolInvocationId == tool.ToolInvocationId)
                            || (x is TranscriptToolResult && ((TranscriptToolResult)x).ToolInvocationId == tool.ToolInvocationId)))
                        .OrderBy(x => x.Ordinal).ToListAsync(cancellationToken);
                    entries = [.. rows.Select(Entry)];
                    evidence = await EvidenceAsync(run.Id, tool.ToolInvocationId, cancellationToken);
                }
                // A delegate call with one subagent stands for it in the trace.
                var subagents = await db.AgentInstances.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.RunId == run.Id
                    && x.ParentInvocationId == tool.ToolInvocationId).Select(x => x.AgentInstanceId).Take(2).ToListAsync(cancellationToken);
                if (subagents is [var subagent]) agent = await CompositionAsync(run, subagent, levels, cancellationToken);
                break;
            case AiTraceNodeKind.Wait:
                var wait = await db.AgentWaits.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.RunId == run.Id && x.WaitId == node.Id)
                    .SingleOrDefaultAsync(cancellationToken) ?? throw Missing();
                if (content && wait is ClientToolWait client) waitResult = client.Result;
                break;
        }
        if (entries is not null || evidence is not null || waitResult is not null) disclosed |= AgentTraceLevels.Content;
        if (agent?.SystemPrompt is not null) disclosed |= AgentTraceLevels.SystemPrompt;
        await traces.AuditAsync([(traced.Subject, granted.Audited & disclosed)], request.NodeId, cancellationToken);
        return new()
        {
            Levels = (AiTraceLevels)levels, ContentNeedsRepositories = granted.ContentNeedsRepositories, Entries = entries, Evidence = evidence,
            WaitResult = waitResult, Inputs = inputs, Agent = agent
        };
    }

    // The agent's composition with its prompt's sections, and with System prompt the prompt with the run's output schema replaced by the marker.
    private async Task<AiTraceAgentComposition> CompositionAsync(AgentRun run, Guid instance, AgentTraceLevels levels, CancellationToken cancellationToken)
    {
        var composition = await db.AgentInstances.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.AgentInstanceId == instance).Select(x => x.Composition)
            .SingleAsync(cancellationToken);
        var prompt = await PromptAsync(run, composition, cancellationToken);
        var schema = await db.AgentRunCompositions.AsNoTracking().Where(x => x.RunId == run.Id).Select(x => x.OutputSchema).SingleOrDefaultAsync(cancellationToken);
        return new()
        {
            Composition = (AiAgentComposition)composition, IncludedSections = Included(prompt), OmittedSections = Omitted(prompt),
            SystemPrompt = SystemPrompt(prompt, schema, levels)
        };
    }

    private Task<AiPromptDefinition?> PromptAsync(AgentRun run, AgentComposition composition, CancellationToken cancellationToken) =>
        (from prompt in db.AgentRunPrompts.AsNoTracking()
         join definition in db.AiPromptDefinitions.AsNoTracking() on new { prompt.TenantId, Hash = prompt.PromptHash } equals new { definition.TenantId, definition.Hash }
         where prompt.RunId == run.Id && prompt.Composition == composition
         select definition).SingleOrDefaultAsync(cancellationToken);

    private static string[] Included(AiPromptDefinition? prompt) => prompt?.Sections.Select(x => x.Id).ToArray() ?? [];

    private static AiOmittedSection[] Omitted(AiPromptDefinition? prompt) =>
        prompt?.Omissions.Select(x => new AiOmittedSection { Id = x.Id, Reason = x.Reason }).ToArray() ?? [];

    private static string? SystemPrompt(AiPromptDefinition? prompt, string? outputSchema, AgentTraceLevels levels) =>
        (levels & AgentTraceLevels.SystemPrompt) != 0 && prompt is not null
            ? PromptComposer.WithOutputSchemaMarker(prompt.Text, outputSchema, AiTraceRunInputs.OutputSchemaMarker)
            : null;

    private async Task<AiTraceRunInputs> InputsAsync(AgentRun run, AgentTraceLevels levels, CancellationToken cancellationToken)
    {
        var content = (levels & AgentTraceLevels.Content) != 0;
        var composition = await db.AgentRunCompositions.AsNoTracking().SingleOrDefaultAsync(x => x.RunId == run.Id, cancellationToken);
        var prompt = await PromptAsync(run, AgentComposition.Main, cancellationToken);
        var message = content
            ? await db.ConversationMessages.AsNoTracking().Where(x => x.MessageId == run.MessageId).Select(x => x.Text).SingleOrDefaultAsync(cancellationToken)
            : null;
        var clientTools = content
            ? await (from tool in db.AgentRunTools.AsNoTracking()
                     join definition in db.AiToolDefinitions.AsNoTracking() on new { tool.TenantId, Hash = tool.ToolDefinitionHash } equals new { definition.TenantId, definition.Hash }
                     where tool.RunId == run.Id && tool.Composition == AgentComposition.Main && definition.Kind == AiToolKind.Client
                     orderby tool.Ordinal
                     select new AiTraceClientTool { Name = definition.Name, Description = definition.Description, ParametersSchema = definition.ParametersSchema })
                .ToListAsync(cancellationToken)
            : null;
        return new()
        {
            IncludedSections = Included(prompt), OmittedSections = Omitted(prompt),
            Message = message, OutputSchema = content ? composition?.OutputSchema : null, ClientTools = clientTools,
            SystemPrompt = SystemPrompt(prompt, composition?.OutputSchema, levels)
        };
    }

    // The context an agent starts with ends at its task: the last entry before its first step, which for a fork follows its parent's copied transcript.
    private async Task<int> TaskOrdinalAsync(Guid instance, CancellationToken cancellationToken) =>
        await db.AgentTranscript.Where(x => x.AgentInstanceId == instance && x.StepNumber == 0).MaxAsync(x => (int?)x.Ordinal, cancellationToken) ?? 0;

    private async Task<IReadOnlyList<AiTraceEntry>> StartAsync(Guid instance, CancellationToken cancellationToken)
    {
        var task = await TaskOrdinalAsync(instance, cancellationToken);
        return [.. (await db.AgentTranscript.AsNoTracking().Where(x => x.AgentInstanceId == instance && x.Ordinal <= task && !(x is TranscriptReasoning))
            .OrderBy(x => x.Ordinal).ToListAsync(cancellationToken)).Select(Entry)];
    }

    private IQueryable<AgentTranscriptEntry> Entries(Guid instance, int after) => db.AgentTranscript.AsNoTracking()
        .Where(x => x.AgentInstanceId == instance && x.Ordinal > after && !(x is TranscriptReasoning)).OrderBy(x => x.Ordinal);

    private Task<IReadOnlyList<AiRunEvidence>> EvidenceAsync(Guid run, Guid tool, CancellationToken cancellationToken) =>
        RunEvidence.ReadAsync(db, access, run, tool, cancellationToken);

    private static AiTraceEntry Entry(AgentTranscriptEntry entry) => entry switch
    {
        TranscriptUserInput x => new() { Kind = AiTraceEntryKind.UserInput, StepNumber = x.StepNumber, CreatedAt = x.CreatedAt, Text = x.Text },
        TranscriptAssistantText x => new() { Kind = AiTraceEntryKind.AssistantText, StepNumber = x.StepNumber, CreatedAt = x.CreatedAt, Text = x.Text },
        TranscriptRuntimeNote x => new() { Kind = AiTraceEntryKind.RuntimeNote, StepNumber = x.StepNumber, CreatedAt = x.CreatedAt, Text = x.Text },
        TranscriptToolCall x => new()
        {
            Kind = AiTraceEntryKind.ToolCall, StepNumber = x.StepNumber, CreatedAt = x.CreatedAt, Text = x.Arguments, ToolInvocationId = x.ToolInvocationId,
            ToolName = x.ToolName
        },
        TranscriptToolResult x => new()
        {
            Kind = AiTraceEntryKind.ToolResult, StepNumber = x.StepNumber, CreatedAt = x.CreatedAt, Text = x.Content, ToolInvocationId = x.ToolInvocationId,
            IsError = x.IsError
        },
        _ => new() { Kind = AiTraceEntryKind.SegmentStarted, StepNumber = entry.StepNumber, CreatedAt = entry.CreatedAt }
    };

    private static async Task RequireAsync(Task<bool> exists)
    {
        if (!await exists) throw Missing();
    }

    private static OperationFailure Missing() => new(FailureCode.NotFound, "The node is not part of this run's trace.");

    private static (AiTraceNodeKind Kind, Guid Id, int Number) Parse(string node)
    {
        if (node == Ids.Run) return (AiTraceNodeKind.Run, Guid.Empty, 0);
        var fields = node.Split(':');
        AiTraceNodeKind? kind = fields[0] switch
        {
            "agent" => AiTraceNodeKind.Agent, "attempt" => AiTraceNodeKind.Attempt, "call" => AiTraceNodeKind.ModelCall,
            "tool" => AiTraceNodeKind.Tool, "wait" => AiTraceNodeKind.Wait, _ => null
        };
        if (kind is { } known && fields.Length == (known == AiTraceNodeKind.Attempt ? 3 : 2) && Guid.TryParseExact(fields[1], "N", out var id))
        {
            if (known != AiTraceNodeKind.Attempt) return (known, id, 0);
            if (int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0) return (known, id, number);
        }
        throw new OperationFailure(FailureCode.InvalidArgument, "The node ID does not name a trace node.");
    }
}
