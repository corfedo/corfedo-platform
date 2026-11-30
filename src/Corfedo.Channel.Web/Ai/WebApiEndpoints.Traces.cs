using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // The caller's trace levels and the Agent traces setting, run lists, traces and trace nodes, and the administrator's run cancel. The
    // setting change and the cancel pass the Web API antiforgery check.
    private static void MapTraces(RouteGroupBuilder secured)
    {
        var traces = secured.MapGroup("/ai/traces");
        traces.MapGet("/levels", AgentTraceLevels).WithName("browserAgentTraceLevels");
        traces.MapPost("/levels", SetAgentTraceLevels).WithName("browserSetAgentTraceLevels");
        traces.MapGet("/runs", AgentRuns).WithName("browserAgentRuns");
        traces.MapGet("/runs/{runId:guid}", AgentRunTrace).WithName("browserAgentRunTrace");
        traces.MapGet("/runs/{runId:guid}/node", AgentTraceNode).WithName("browserAgentTraceNode");
        traces.MapPost("/runs/{runId:guid}/cancel", CancelWorkspaceAgentRun).WithName("browserCancelWorkspaceAgentRun");
    }

    // Ends any unfinished run of the workspace at once, for holders of AI management.
    private static async Task<Ok<BrowserAgentRunCancellation>> CancelWorkspaceAgentRun(Guid runId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CancelWorkspaceAgentRunRequest { RunId = runId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAgentRunCancellation { Outcome = (BrowserCancelAgentRunOutcome)result.Outcome });
    }

    private static async Task<Ok<BrowserAgentTraceLevels>> AgentTraceLevels(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetAgentTraceLevelsRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAgentTraceLevels
        {
            Access = TraceAccess(result.Access), Setting = result.Setting is { } setting ? AgentTracesSetting(setting) : null,
            Revision = BrowserMapping.Revision(result.Revision)
        });
    }

    private static async Task<Ok<BrowserRunPage>> AgentRuns(BrowserTraceScope? scope, Guid? actor, BrowserRunOrigin? origin, BrowserRunFilter? outcome,
        Guid? profile, DateTimeOffset? from, DateTimeOffset? to, [FromQuery(Name = "q")] string? query, string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new ListAgentRunsRequest
        {
            Scope = Scope(scope), ActorId = actor, Origin = origin is { } o ? BrowserSearchMapping.Input<AiRunOrigin>(o) : null,
            Outcome = outcome is { } filter ? BrowserSearchMapping.Input<AiTraceRunFilter>(filter) : null, ProfileId = profile, From = from, To = to,
            Query = query, Cursor = cursor, Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRunPage
        {
            Runs = [.. page.Runs.Select(x => new BrowserRunSummary
            {
                RunId = x.RunId, ConversationId = x.ConversationId, ConversationTitle = x.ConversationTitle, ActorId = x.ActorId, ActorName = x.ActorName,
                Origin = BrowserSearchMapping.As<BrowserRunOrigin>(x.Origin), ClientName = x.ClientName, ClientVersion = x.ClientVersion,
                ProfileId = x.ProfileId, ProfileName = x.ProfileName, Model = x.Model, Status = BrowserSearchMapping.As<BrowserTraceStatus>(x.Status),
                Outcome = (BrowserAgentRunOutcome?)x.Outcome, CreatedAt = x.CreatedAt, CompletedAt = x.CompletedAt, ModelCalls = x.ModelCalls,
                ToolCalls = x.ToolCalls, Cost = x.Cost, Levels = Levels(x.Levels), Turn = x.Turn, Question = x.Question
            })],
            NextCursor = page.NextCursor, Access = new() { OwnRuns = Levels(page.OwnRuns), EveryRun = Levels(page.EveryRun) },
            Origins = [.. page.Origins.Select(x => BrowserSearchMapping.As<BrowserRunOrigin>(x))]
        });
    }

    private static async Task<Ok<BrowserRunTrace>> AgentRunTrace(Guid runId, BrowserTraceScope? scope, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var trace = await gateway.InvokeAsync(new GetAgentRunTraceRequest { RunId = runId, Scope = Scope(scope) }, WebApiSecurity.Authority(context),
            cancellationToken);
        var run = trace.Run;
        return TypedResults.Ok(new BrowserRunTrace
        {
            Run = new()
            {
                RunId = run.RunId, ConversationId = run.ConversationId, ConversationTitle = run.ConversationTitle, ConversationOwned = run.ConversationOwned,
                ActorId = run.ActorId, ActorName = run.ActorName, Origin = BrowserSearchMapping.As<BrowserRunOrigin>(run.Origin), ClientName = run.ClientName,
                ClientVersion = run.ClientVersion, ProfileId = run.ProfileId, ProfileVersion = run.ProfileVersion, ProfileName = run.ProfileName,
                Model = run.Model, SubagentModel = run.SubagentModel, Status = BrowserSearchMapping.As<BrowserTraceStatus>(run.Status),
                Outcome = (BrowserAgentRunOutcome?)run.Outcome, FailureCategory = run.FailureCategory, CreatedAt = run.CreatedAt, CompletedAt = run.CompletedAt,
                ModelCallBudget = run.ModelCallBudget, ModelCallsAdmitted = run.ModelCallsAdmitted, CostCap = run.CostCap, CostCommitted = run.CostCommitted,
                CostReserved = run.CostReserved, Turn = run.Turn, Question = run.Question, CancellationRequestedAt = run.CancellationRequestedAt,
                CancellationRequestedBy = run.CancellationRequestedBy, CancellationRequestedByName = run.CancellationRequestedByName
            },
            Nodes = [.. trace.Nodes.Select(x => new BrowserTraceNode
            {
                NodeId = x.NodeId, ParentId = x.ParentId, Kind = BrowserSearchMapping.As<BrowserTraceNodeKind>(x.Kind),
                Status = BrowserSearchMapping.As<BrowserTraceStatus>(x.Status), StartedAt = x.StartedAt, EndedAt = x.EndedAt, Name = x.Name, Arguments = x.Arguments,
                FailureCategory = x.FailureCategory, ErrorCode = x.ErrorCode, Depth = x.Depth, AttemptNumber = x.AttemptNumber, StepNumber = x.StepNumber,
                CallKind = x.CallKind is { } kind ? BrowserSearchMapping.As<BrowserModelCallKind>(kind) : null,
                ToolKind = x.ToolKind is { } tool ? BrowserSearchMapping.As<BrowserRunToolKind>(tool) : null,
                WaitKind = x.WaitKind is { } wait ? BrowserSearchMapping.As<BrowserTraceWaitKind>(wait) : null, ResultCount = x.ResultCount,
                EvidenceCount = x.EvidenceCount, InputTokens = x.InputTokens, OutputTokens = x.OutputTokens, CacheReadTokens = x.CacheReadTokens,
                CacheWriteTokens = x.CacheWriteTokens, ReasoningTokens = x.ReasoningTokens, Cost = x.Cost,
                CostSource = x.CostSource is { } source ? BrowserSearchMapping.As<BrowserCostSource>(source) : null, CostEstimate = x.CostEstimate,
                TotalCost = x.TotalCost, AttemptOutcome = x.AttemptOutcome is { } ended ? BrowserSearchMapping.As<BrowserAttemptOutcome>(ended) : null
            })],
            Levels = Levels(trace.Levels), ContentNeedsRepositories = trace.ContentNeedsRepositories, ReadAt = trace.ReadAt
        });
    }

    private static async Task<Ok<BrowserTraceNodeDetail>> AgentTraceNode(Guid runId, [FromQuery(Name = "id")] string nodeId, BrowserTraceScope? scope,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var node = await gateway.InvokeAsync(new GetAgentTraceNodeRequest { RunId = runId, NodeId = nodeId, Scope = Scope(scope) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserTraceNodeDetail
        {
            Levels = Levels(node.Levels), ContentNeedsRepositories = node.ContentNeedsRepositories,
            Entries = node.Entries?.Select(x => new BrowserTraceEntry
            {
                Kind = BrowserSearchMapping.As<BrowserTraceEntryKind>(x.Kind), StepNumber = x.StepNumber, CreatedAt = x.CreatedAt, Text = x.Text,
                ToolInvocationId = x.ToolInvocationId, ToolName = x.ToolName, IsError = x.IsError
            }).ToArray(),
            Evidence = node.Evidence?.Select(RunEvidence).ToArray(),
            WaitResult = node.WaitResult,
            Inputs = node.Inputs is { } inputs ? new()
            {
                IncludedSections = inputs.IncludedSections, OmittedSections = [.. inputs.OmittedSections.Select(x => new BrowserOmittedSection { Id = x.Id, Reason = x.Reason })],
                Message = inputs.Message, OutputSchema = inputs.OutputSchema, SystemPrompt = inputs.SystemPrompt,
                ClientTools = inputs.ClientTools?.Select(x => new BrowserTraceClientTool { Name = x.Name, Description = x.Description, ParametersSchema = x.ParametersSchema })
                    .ToArray()
            } : null,
            Agent = node.Agent is { } agent
                ? new()
                {
                    Composition = BrowserSearchMapping.As<BrowserAgentComposition>(agent.Composition), IncludedSections = agent.IncludedSections,
                    OmittedSections = [.. agent.OmittedSections.Select(x => new BrowserOmittedSection { Id = x.Id, Reason = x.Reason })], SystemPrompt = agent.SystemPrompt
                } : null
        });
    }

    private static async Task<Ok<BrowserAgentTracesChanged>> SetAgentTraceLevels(BrowserAgentTracesChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetAgentTraceLevelsRequest
        {
            OwnRuns = Levels(request.OwnRuns), EveryRun = Levels(request.EveryRun), ExpectedRevision = BrowserMapping.RevisionOrZero(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAgentTracesChanged { Setting = AgentTracesSetting(result.Setting), Revision = BrowserMapping.Revision(result.Revision) });
    }

    /// <summary>Mine, the default, is the caller's own runs; All every run of the workspace.</summary>
    private static AiTraceScope Scope(BrowserTraceScope? scope) => scope switch
    {
        null or BrowserTraceScope.Mine => AiTraceScope.Own, BrowserTraceScope.All => AiTraceScope.All,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unknown run scope.")
    };

    private static BrowserAgentTracesSetting AgentTracesSetting(TenantAgentTraces setting) => new()
    {
        OwnRuns = Levels(setting.OwnRuns), EveryRun = Levels(setting.EveryRun), EveryRunAvailable = Levels(setting.EveryRunCeiling)
    };

    private static BrowserTraceAccess TraceAccess(AgentTraceAccessLevels levels) => new() { OwnRuns = Levels(levels.OwnRuns), EveryRun = Levels(levels.EveryRun) };

    private static readonly (AiTraceLevels Level, BrowserTraceLevel Browser)[] TraceLevels =
    [
        (AiTraceLevels.Structure, BrowserTraceLevel.Structure), (AiTraceLevels.Content, BrowserTraceLevel.Content),
        (AiTraceLevels.SystemPrompt, BrowserTraceLevel.SystemPrompt), (AiTraceLevels.Costs, BrowserTraceLevel.Costs)
    ];

    private static BrowserTraceLevel[] Levels(AiTraceLevels levels) => [.. TraceLevels.Where(x => (levels & x.Level) != 0).Select(x => x.Browser)];

    private static AiTraceLevels Levels(IReadOnlyList<BrowserTraceLevel> levels) =>
        TraceLevels.Where(x => levels.Contains(x.Browser)).Aggregate(AiTraceLevels.None, (held, x) => held | x.Level);
}
