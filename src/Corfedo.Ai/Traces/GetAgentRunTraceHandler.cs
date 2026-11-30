using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Traces;

/// <summary>
/// A run's node tree read from its records in one response: the run, its root agent, each agent's attempts, the steps each attempt committed
/// followed by its interrupted calls and its call in progress, each step's tool calls, the subagents of delegate calls and the waits of client
/// calls. A step is the settled call with its instance and step number; when an empty step was repeated after recovery, the step's entries
/// and tool calls belong to its last settled call. Cost fields are filled with Costs, tool and subagent arguments with Content.
/// </summary>
public sealed class GetAgentRunTraceHandler(CorfedoDbContext db, AgentTraceAccess traces, TimeProvider time)
    : IOperationHandler<GetAgentRunTraceRequest, GetAgentRunTraceResponse>
{
    // Enough for a row's short form (repository and path, query, start of a task); a trace can hold tens of thousands of tool calls, and
    // node details return the arguments whole.
    public const int MaximumArgumentsLength = 300;

    public async ValueTask<GetAgentRunTraceResponse> Handle(GetAgentRunTraceRequest request, CancellationToken cancellationToken)
    {
        var (traced, access) = await TraceRuns.FindAsync(db, traces, request.RunId, request.Scope, cancellationToken);
        var run = traced.Run;
        var levels = access.Levels;
        var costs = (levels & AgentTraceLevels.Costs) != 0;
        var content = (levels & AgentTraceLevels.Content) != 0;
        var readAt = time.GetUtcNow();

        var instances = await db.AgentInstances.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.RunId == run.Id)
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        Guid[] instanceIds = [.. instances.Select(x => x.AgentInstanceId)];
        var attempts = await db.AgentInstanceAttempts.AsNoTracking()
            .Where(x => instanceIds.Contains(x.AgentInstanceId))
            .ToListAsync(cancellationToken);
        var calls = await db.ModelCalls.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.RunId == run.Id).ToListAsync(cancellationToken);
        var tools = await db.ToolInvocations.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.RunId == run.Id)
            .ToListAsync(cancellationToken);
        var waits = await db.AgentWaits.AsNoTracking().Where(x => instanceIds.Contains(x.AgentInstanceId)).ToListAsync(cancellationToken);
        var evidence = await db.EvidenceOccurrences.AsNoTracking()
            .Where(x => x.RunId == run.Id)
            .GroupBy(x => x.ToolInvocationId)
            .Select(x => new { x.Key, Count = x.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

        // A fork's transcript starts with copies of its parent's tool calls; each call's arguments come from the instance that made it.
        var callers = tools.ToDictionary(x => x.ToolInvocationId, x => x.AgentInstanceId);
        var arguments = content
            ? (await db.AgentTranscript.AsNoTracking().OfType<TranscriptToolCall>()
                .Where(x => instanceIds.Contains(x.AgentInstanceId))
                .Select(x => new { x.AgentInstanceId, x.ToolInvocationId, Arguments = x.Arguments.Substring(0, MaximumArgumentsLength + 1) })
                .ToListAsync(cancellationToken))
                .Where(x => callers.GetValueOrDefault(x.ToolInvocationId) == x.AgentInstanceId)
                .ToDictionary(x => x.ToolInvocationId, x => Shorten(x.Arguments))
            : [];

        // The profile name, the question and the names of the actors the run shows.
        var profile = await db.AgentProfiles.AsNoTracking()
            .Where(x => x.ProfileId == run.ProfileId && !x.IsDeleted)
            .Select(x => x.Name)
            .SingleOrDefaultAsync(cancellationToken);
        var message = await db.ConversationMessages.AsNoTracking()
            .Where(x => x.MessageId == run.MessageId)
            .Select(x => new { x.Ordinal, Text = content ? x.Text : null })
            .SingleAsync(cancellationToken);
        Guid[] named = run.CancellationRequestedBy is { } canceller ? [run.EffectiveActorId, canceller] : [run.EffectiveActorId];
        var names = await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking()
            .Where(x => named.Contains(x.ActorId))
            .ToDictionaryAsync(x => x.ActorId, x => x.DisplayName, cancellationToken);

        var tree = new TraceTree(instances, attempts, calls, tools, waits, evidence, arguments, costs);
        var nodes = tree.Build(run);
        await traces.AuditAsync([(traced.Subject, access.Audited & AgentTraceLevels.Content)], null, cancellationToken);
        return new()
        {
            Run = new()
            {
                RunId = run.Id,
                ConversationId = run.ConversationId,
                ConversationTitle = content ? traced.Title : null,
                ConversationOwned = traced.Owner == traces.Viewer,
                ActorId = run.EffectiveActorId,
                ActorName = names.GetValueOrDefault(run.EffectiveActorId),
                Origin = (AiRunOrigin)run.Origin,
                ClientName = run.ClientName,
                ClientVersion = run.ClientVersion,
                ProfileId = run.ProfileId,
                ProfileVersion = run.ProfileVersion,
                ProfileName = profile,
                Model = run.Model,
                SubagentModel = run.SubagentModel,
                Status = nodes[0].Status,
                Outcome = (AiRunOutcome?)run.Outcome,
                FailureCategory = run.FailureCategory,
                CreatedAt = run.CreatedAt,
                CompletedAt = run.CompletedAt,
                ModelCallBudget = run.ModelCallBudget,
                ModelCallsAdmitted = run.ModelCallsAdmitted,
                CostCap = costs ? run.CostCap : null,
                CostCommitted = costs ? run.CostCommitted : null,
                CostReserved = costs ? run.CostReserved : null,
                Turn = message.Ordinal,
                Question = message.Text,
                CancellationRequestedAt = run.CancellationRequestedAt,
                CancellationRequestedBy = run.CancellationRequestedBy,
                CancellationRequestedByName = run.CancellationRequestedBy is { } by ? names.GetValueOrDefault(by) : null
            },
            Nodes = nodes,
            Levels = (AiTraceLevels)levels,
            ContentNeedsRepositories = access.ContentNeedsRepositories,
            ReadAt = readAt
        };
    }

    private static string Shorten(string text) => text.Length <= MaximumArgumentsLength ? text : text[..(MaximumArgumentsLength - 1)] + "…";

    /// <summary>Node identities: stable for a run's records, so the client keeps its selection and expansion across refetches.</summary>
    internal static class Ids
    {
        public const string Run = "run";
        public static string Agent(Guid id) => $"agent:{id:N}";
        public static string Attempt(Guid instance, int number) => $"attempt:{instance:N}:{number}";
        public static string Call(Guid id) => $"call:{id:N}";
        public static string Tool(Guid id) => $"tool:{id:N}";
        public static string Wait(Guid id) => $"wait:{id:N}";
    }

    private sealed class TraceTree(List<AgentInstance> instances, List<AgentInstanceAttempt> attempts, List<ModelCall> calls,
        List<ToolInvocation> tools, List<AgentWait> waits, Dictionary<Guid, int> evidence, Dictionary<Guid, string> arguments, bool costs)
    {
        private readonly List<AiTraceNode> _nodes = [];
        private readonly ILookup<Guid, AgentInstanceAttempt> _attempts = attempts.ToLookup(x => x.AgentInstanceId);
        private readonly ILookup<Guid, ModelCall> _calls = calls.ToLookup(x => x.AgentInstanceId);
        private readonly ILookup<(Guid, int), ToolInvocation> _tools = tools.ToLookup(x => (x.AgentInstanceId, x.StepNumber));
        private readonly ILookup<Guid, AgentInstance> _children =
            instances.Where(x => x.ParentInvocationId is not null).ToLookup(x => x.ParentInvocationId!.Value);
        private readonly Dictionary<Guid, ClientToolWait> _clientWaits = waits.OfType<ClientToolWait>().ToDictionary(x => x.ToolInvocationId);
        private readonly HashSet<Guid> _openWaits = [.. waits.Where(x => x.State == AgentWaitState.Open).Select(x => x.ToolInvocationId)];

        public List<AiTraceNode> Build(AgentRun run)
        {
            var index = _nodes.Count;
            _nodes.Add(null!);
            var total = new Totals();
            var states = instances.Select(x => x.State).ToHashSet();
            foreach (var root in instances.Where(x => x.ParentInvocationId is null))
                total += Agent(root, GetAgentRunTraceHandler.Ids.Run);
            _nodes[index] = new()
            {
                NodeId = GetAgentRunTraceHandler.Ids.Run,
                Kind = AiTraceNodeKind.Run,
                StartedAt = run.CreatedAt,
                EndedAt = run.CompletedAt,
                Name = run.Model,
                Status = TraceStatus.Of(run.Outcome, states.Contains(AgentInstanceState.Running), states.Contains(AgentInstanceState.Runnable),
                    states.Contains(AgentInstanceState.Awaiting)),
                FailureCategory = run.FailureCategory,
                InputTokens = total.Input,
                OutputTokens = total.Output,
                TotalCost = costs ? total.Cost : null
            };
            return _nodes;
        }

        private Totals Agent(AgentInstance instance, string parent)
        {
            var id = GetAgentRunTraceHandler.Ids.Agent(instance.AgentInstanceId);
            var index = _nodes.Count;
            _nodes.Add(null!);
            var total = new Totals();
            var owned = Owners(instance.AgentInstanceId);
            var placed = new HashSet<Guid>();
            foreach (var attempt in _attempts[instance.AgentInstanceId].OrderBy(x => x.AttemptNumber))
                total += Attempt(instance, attempt, id, owned, placed);

            // Tool calls of a step whose call is not in the trace stay visible under their agent.
            foreach (var tool in tools
                .Where(x => x.AgentInstanceId == instance.AgentInstanceId && !placed.Contains(x.ToolInvocationId))
                .OrderBy(x => x.StepNumber)
                .ThenBy(x => x.Ordinal))
                total += Tool(tool, id);

            _nodes[index] = new()
            {
                NodeId = id,
                ParentId = parent,
                Kind = AiTraceNodeKind.Agent,
                Status = TraceStatus.Of(instance.State),
                StartedAt = instance.CreatedAt,
                EndedAt = instance.CompletedAt,
                Name = instance.Model,
                Depth = instance.Depth,
                FailureCategory = instance.FailureCategory,
                Arguments = instance.ParentInvocationId is { } invocation ? arguments.GetValueOrDefault(invocation) : null,
                InputTokens = total.Input,
                OutputTokens = total.Output,
                TotalCost = costs ? total.Cost : null
            };
            return total;
        }

        // The settled call that owns each step number's entries and tool calls: the last one, because an earlier settled call with the same
        // number committed no entries.
        private Dictionary<int, Guid> Owners(Guid instance) => _calls[instance]
            .Where(x => x.State == ModelCallState.Settled)
            .GroupBy(x => x.StepNumber)
            .ToDictionary(x => x.Key, x => x.MaxBy(y => y.AdmittedAt)!.CallId);

        private Totals Attempt(AgentInstance instance, AgentInstanceAttempt attempt, string parent, Dictionary<int, Guid> owned,
            HashSet<Guid> placed)
        {
            var id = GetAgentRunTraceHandler.Ids.Attempt(instance.AgentInstanceId, attempt.AttemptNumber);
            var index = _nodes.Count;
            _nodes.Add(null!);
            var total = new Totals();

            // Settled calls by step, then interrupted calls, then the call in progress.
            var mine = _calls[instance.AgentInstanceId].Where(x => x.ExecutionVersion == attempt.ExecutionVersion).ToList();
            foreach (var call in mine.Where(x => x.State == ModelCallState.Settled).OrderBy(x => x.StepNumber).ThenBy(x => x.AdmittedAt)
                .Concat(mine.Where(x => x.State == ModelCallState.Interrupted).OrderBy(x => x.AdmittedAt))
                .Concat(mine.Where(x => x.State == ModelCallState.Admitted).OrderBy(x => x.AdmittedAt)))
                total += Call(call, id, owned.GetValueOrDefault(call.StepNumber) == call.CallId, placed);

            _nodes[index] = new()
            {
                NodeId = id,
                ParentId = parent,
                Kind = AiTraceNodeKind.Attempt,
                Status = TraceStatus.Of(attempt.Outcome),
                StartedAt = attempt.StartedAt,
                EndedAt = attempt.EndedAt,
                AttemptNumber = attempt.AttemptNumber,
                FailureCategory = attempt.FailureCategory,
                AttemptOutcome = (AiAttemptOutcome?)attempt.Outcome,
                InputTokens = total.Input,
                OutputTokens = total.Output,
                TotalCost = costs ? total.Cost : null
            };
            return total;
        }

        private Totals Call(ModelCall call, string parent, bool step, HashSet<Guid> placed)
        {
            var id = GetAgentRunTraceHandler.Ids.Call(call.CallId);
            var charged = call.State == ModelCallState.Admitted ? (decimal?)null : call.Cost ?? call.CostEstimate;
            _nodes.Add(new()
            {
                NodeId = id,
                ParentId = parent,
                Kind = AiTraceNodeKind.ModelCall,
                Status = TraceStatus.Of(call.State),
                StartedAt = call.AdmittedAt,
                EndedAt = call.SettledAt,
                Name = call.Model,
                AttemptNumber = call.AttemptNumber,
                StepNumber = call.StepNumber,
                CallKind = (AiModelCallKind)call.Kind,
                InputTokens = call.InputTokens,
                OutputTokens = call.OutputTokens,
                CacheReadTokens = call.CacheReadTokens,
                CacheWriteTokens = call.CacheWriteTokens,
                ReasoningTokens = call.ReasoningTokens,
                Cost = costs ? charged ?? call.CostEstimate : null,
                CostSource = costs ? (AiCostSource?)call.CostSource : null,
                CostEstimate = costs ? call.CostEstimate : null
            });
            var total = new Totals { Input = call.InputTokens ?? 0, Output = call.OutputTokens ?? 0, Cost = charged ?? 0 };
            if (!step) return total;

            // The step's tool calls belong to the call that owns the step.
            foreach (var tool in _tools[(call.AgentInstanceId, call.StepNumber)].OrderBy(x => x.Ordinal))
            {
                placed.Add(tool.ToolInvocationId);
                total += Tool(tool, id);
            }
            return total;
        }

        private Totals Tool(ToolInvocation tool, string parent)
        {
            var id = GetAgentRunTraceHandler.Ids.Tool(tool.ToolInvocationId);
            var index = _nodes.Count;
            _nodes.Add(null!);
            var total = new Totals();
            foreach (var child in _children[tool.ToolInvocationId].OrderBy(x => x.CreatedAt))
                total += Agent(child, id);
            if (_clientWaits.GetValueOrDefault(tool.ToolInvocationId) is { } wait)
                _nodes.Add(new()
                {
                    NodeId = GetAgentRunTraceHandler.Ids.Wait(wait.WaitId),
                    ParentId = id,
                    Kind = AiTraceNodeKind.Wait,
                    Status = TraceStatus.Of(wait.Outcome),
                    StartedAt = wait.CreatedAt,
                    EndedAt = wait.ResolvedAt,
                    WaitKind = AiWaitKind.ClientTool
                });

            var delegated = tool.Kind == ToolInvocationKind.Delegate;
            _nodes[index] = new()
            {
                NodeId = id,
                ParentId = parent,
                Kind = AiTraceNodeKind.Tool,
                Status = TraceStatus.Of(tool.State, _openWaits.Contains(tool.ToolInvocationId)),
                StartedAt = tool.StartedAt,
                EndedAt = tool.CompletedAt,
                Name = tool.Name,
                Arguments = arguments.GetValueOrDefault(tool.ToolInvocationId),
                StepNumber = tool.StepNumber,
                ToolKind = (AiRunToolKind)tool.Kind,
                ErrorCode = tool.ErrorCode,
                ResultCount = tool.ResultCount,
                EvidenceCount = evidence.GetValueOrDefault(tool.ToolInvocationId),
                InputTokens = delegated ? total.Input : null,
                OutputTokens = delegated ? total.Output : null,
                TotalCost = costs && delegated ? total.Cost : null
            };
            return total;
        }
    }

    private readonly record struct Totals
    {
        public long Input { get; init; }
        public long Output { get; init; }
        public decimal Cost { get; init; }

        public static Totals operator +(Totals left, Totals right) =>
            new() { Input = left.Input + right.Input, Output = left.Output + right.Output, Cost = left.Cost + right.Cost };
    }
}
