using Corfedo.Ai.Context;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Tools;
using Corfedo.Ai.Files.Tools;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Runs;
using Corfedo.Ai.Schemas;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;

namespace Corfedo.Ai.Execution.Writing;

/// <summary>
/// The delegate and client tool calls of a committed step, in the step's transaction. Each call either opens its wait or is answered at once
/// with a typed failure, so every such call ends the commit with an open wait or a result and a resumed instance never makes it again.
/// A delegate call is admitted within the per-response call limit, the run's depth and the fan-out of the step, and only when the
/// unreserved call budget covers a final call for each admitted child of the step; otherwise every delegate call of the step receives
/// <c>budget_insufficient</c>. An admitted child is a new runnable instance holding its reserved final call, due at once.
/// A client tool call is requested once, unless the run's client is unresponsive or the arguments do not conform to the declared schema.
/// </summary>
internal static class StepWaits
{
    public const string DepthExceeded = "depth_exceeded", FanOutExceeded = "fan_out_exceeded", BudgetInsufficient = "budget_insufficient";

    private sealed record Call
    {
        public required AgentToolCallWrite Write { get; init; }
        public required int Ordinal { get; init; }
    }

    /// <summary>Opens the waits and returns the results of the calls answered at once; the step's invocations are saved.</summary>
    public static async Task<IReadOnlyList<AgentToolResultWrite>> OpenAsync(CorfedoDbContext db, AgentRunWork work,
        AgentExecutionOptions options, AgentFence fence, AgentStepWrite step, List<AgentEventPayload> events, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var calls = step.ToolCalls
            .Select((write, ordinal) => new Call { Write = write, Ordinal = ordinal })
            .Where(x => x.Write.Kind is ToolInvocationKind.Delegate or ToolInvocationKind.Client)
            .ToArray();
        if (calls.Length == 0) return [];

        var (tenant, runId, instanceId) = (fence.TenantId, fence.RunId, fence.AgentInstanceId);
        var run = await db.AgentRuns.AsNoTracking().Where(x => x.Id == runId).Select(x => new
        {
            x.ToolCallsPerResponse,
            x.MaximumDepth,
            x.MaximumFanOut,
            x.ModelCallBudget,
            x.ModelCallsAdmitted,
            x.FinalCallsReserved,
            x.Deadline,
            x.Model,
            x.SubagentModel
        }).SingleAsync(cancellationToken);
        var instance = await db.AgentInstances.AsNoTracking()
            .Where(x => x.AgentInstanceId == instanceId)
            .Select(x => new { x.Depth, x.Deadline, x.Composition })
            .SingleAsync(cancellationToken);

        List<AgentToolResultWrite> answered = [];
        void Answer(Call call, string code, string message) => answered.Add(new()
        {
            ToolInvocationId = call.Write.ToolInvocationId,
            Content = ToolResults.Failure(code, message),
            ErrorCode = code,
            DurationMilliseconds = 0
        });
        void OverLimit(Call call)
        {
            var outcome = AgentTools.OverLimit(run.ToolCallsPerResponse);
            answered.Add(new()
            {
                ToolInvocationId = call.Write.ToolInvocationId,
                Content = outcome.Content,
                ErrorCode = outcome.ErrorCode,
                DurationMilliseconds = 0
            });
        }

        // Delegate calls: the per-response limit, arguments, depth and fan-out per call, then the budget for the admitted ones together.
        List<(Call Call, DelegateArguments Arguments)> admitted = [];
        foreach (var call in calls.Where(x => x.Write.Kind == ToolInvocationKind.Delegate))
        {
            if (call.Ordinal >= run.ToolCallsPerResponse)
            {
                OverLimit(call);
                continue;
            }

            DelegateArguments arguments;
            try
            {
                arguments = ToolArguments.Read<DelegateArguments>(call.Write.Arguments);
            }
            catch (OperationFailure failure)
            {
                Answer(call, FailureCode.InvalidArgument.PublicName(), failure.Message);
                continue;
            }

            if (instance.Depth + 1 > run.MaximumDepth)
                Answer(call, DepthExceeded, $"Subagents may nest at most {run.MaximumDepth} levels deep; do this task yourself.");
            else if (admitted.Count >= run.MaximumFanOut)
                Answer(call, FanOutExceeded, $"A response may start at most {run.MaximumFanOut} subagents; this call was not run.");
            else admitted.Add((call, arguments));
        }

        if (admitted.Count > 0 && run.ModelCallBudget - run.ModelCallsAdmitted - run.FinalCallsReserved < admitted.Count)
        {
            foreach (var (call, _) in admitted)
                Answer(call, BudgetInsufficient, "The run's remaining model calls cannot cover these subagents; continue without delegating.");
            admitted.Clear();
        }

        // Admitted delegate calls: reserve a final call each, then create each child with its wait, transcript and task.
        if (admitted.Count > 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai.runs SET "FinalCallsReserved" = "FinalCallsReserved" + {admitted.Count} WHERE "TenantId" = {tenant} AND "Id" = {runId}
                """, cancellationToken);
            var deadline = Min(now + options.SubagentWait, instance.Deadline, run.Deadline);
            var forked = admitted.Any(x => x.Arguments.Mode == DelegateMode.Fork)
                ? await db.AgentTranscript.AsNoTracking()
                    .Where(x => x.AgentInstanceId == instanceId && x.StepNumber < step.StepNumber)
                    .OrderBy(x => x.Ordinal)
                    .ToListAsync(cancellationToken)
                : [];
            // A fork of an agent with the main composition keeps it, so the subagent rules that apply to the run precede its task.
            IReadOnlyList<string> forkRules =
                admitted.Any(x => x.Arguments.Mode == DelegateMode.Fork) && instance.Composition == AgentComposition.Main
                    ? await SubagentRulesAsync(db, runId, cancellationToken)
                    : [];

            List<Guid> children = [];
            foreach (var (call, arguments) in admitted)
            {
                var fork = arguments.Mode == DelegateMode.Fork;
                var child = new AgentInstance
                {
                    AgentInstanceId = Guid.NewGuid(),
                    TenantId = tenant,
                    RunId = runId,
                    ParentInvocationId = call.Write.ToolInvocationId,
                    ParentInstanceId = instanceId,
                    Depth = instance.Depth + 1,
                    Mode = fork ? AgentInstanceMode.Fork : AgentInstanceMode.Fresh,
                    Composition = fork ? instance.Composition
                        : instance.Depth + 1 < run.MaximumDepth ? AgentComposition.Subagent : AgentComposition.LastLevelSubagent,
                    State = AgentInstanceState.Runnable,
                    Model = run.SubagentModel ?? run.Model,
                    Deadline = deadline,
                    FinalCallReserved = true,
                    CreatedAt = now
                };
                db.AgentInstances.Add(child);
                children.Add(child.AgentInstanceId);
                db.AgentWaits.Add(new SubagentWait
                {
                    WaitId = Guid.NewGuid(),
                    TenantId = tenant,
                    RunId = runId,
                    AgentInstanceId = instanceId,
                    ToolInvocationId = call.Write.ToolInvocationId,
                    State = AgentWaitState.Open,
                    Deadline = deadline,
                    ChildInstanceId = child.AgentInstanceId,
                    CreatedAt = now
                });

                // A fork starts from the parent's transcript before the delegating step, which ends after a complete tool round.
                var ordinal = 0;
                if (fork)
                    foreach (var entry in forked)
                    {
                        var copy = TranscriptEntries.Copy(entry);
                        (copy.TenantId, copy.RunId, copy.AgentInstanceId, copy.Ordinal, copy.StepNumber, copy.CreatedAt) =
                            (tenant, runId, child.AgentInstanceId, ++ordinal, entry.StepNumber, now);
                        db.AgentTranscript.Add(copy);
                    }
                db.AgentTranscript.Add(new TranscriptUserInput
                {
                    TenantId = tenant,
                    RunId = runId,
                    AgentInstanceId = child.AgentInstanceId,
                    Ordinal = ++ordinal,
                    Text = AgentRequests.DelegatedTask(arguments.Task, fork ? forkRules : []),
                    CreatedAt = now
                });
                events.Add(new WaitStartedEvent
                {
                    AgentInstanceId = instanceId,
                    ToolInvocationId = call.Write.ToolInvocationId,
                    WaitKind = AgentWaitKind.Subagent,
                    Deadline = deadline,
                    ChildInstanceId = child.AgentInstanceId
                });
            }

            // The children are due once their rows exist.
            await db.SaveChangesAsync(cancellationToken);
            foreach (var child in children) await work.ScheduleAsync(db, child, Due.Now, cancellationToken);
        }

        // Client tool calls: the per-response limit, the run's client responsiveness, then the declared parameter schema.
        var clientCalls = calls.Where(x => x.Write.Kind == ToolInvocationKind.Client).ToArray();
        if (clientCalls.Length > 0)
        {
            var schemas = await (from tool in db.AgentRunTools.AsNoTracking()
                                 join definition in db.AiToolDefinitions.AsNoTracking() on tool.ToolDefinitionHash equals definition.Hash
                                 where tool.RunId == runId && tool.Composition == AgentComposition.Main && definition.Kind == AiToolKind.Client
                                 select new { definition.Name, definition.ParametersSchema })
                .ToDictionaryAsync(x => x.Name, x => x.ParametersSchema, cancellationToken);
            var unresponsive = await RunWaits.ClientUnresponsiveAsync(db, tenant, runId, cancellationToken);
            var waiting = await RunWaits.AnyOpenClientAsync(db, tenant, runId, cancellationToken);
            var deadline = Min(now + options.ClientToolWait, instance.Deadline, run.Deadline);
            var opened = 0;
            foreach (var call in clientCalls)
            {
                if (call.Ordinal >= run.ToolCallsPerResponse)
                {
                    OverLimit(call);
                    continue;
                }
                if (unresponsive)
                {
                    Answer(call, RunWaits.ClientUnresponsive,
                        "The caller did not answer an earlier client tool call; client tools are unavailable in this run.");
                    continue;
                }

                IReadOnlyList<string>? errors;
                using (var schema = RunSchema.Compile(schemas[call.Write.Name], $"The parameter schema of {call.Write.Name}"))
                    errors = schema.Errors(call.Write.Arguments);
                if (errors is not null)
                {
                    Answer(call, FailureCode.InvalidArgument.PublicName(),
                        $"The arguments do not match the tool's parameters. {string.Join(" ", errors)}");
                    continue;
                }

                db.AgentWaits.Add(new ClientToolWait
                {
                    WaitId = Guid.NewGuid(),
                    TenantId = tenant,
                    RunId = runId,
                    AgentInstanceId = instanceId,
                    ToolInvocationId = call.Write.ToolInvocationId,
                    State = AgentWaitState.Open,
                    Deadline = deadline,
                    CreatedAt = now
                });
                events.Add(new WaitStartedEvent
                {
                    AgentInstanceId = instanceId,
                    ToolInvocationId = call.Write.ToolInvocationId,
                    WaitKind = AgentWaitKind.ClientTool,
                    Deadline = deadline,
                    Name = call.Write.Name,
                    Arguments = call.Write.Arguments
                });
                opened++;
            }
            if (opened > 0 && !waiting) events.Add(new RunStateChangedEvent { Status = AgentRunStatus.WaitingForClient });
        }
        return answered;
    }

    // The rules of a subagent composition that apply to the run, for a fork that keeps the main composition: return_artifact when the run
    // offers it, and plain-text answers when the run has an output schema.
    private static async Task<IReadOnlyList<string>> SubagentRulesAsync(CorfedoDbContext db, Guid run, CancellationToken cancellationToken)
    {
        var returnsArtifacts = await (from tool in db.AgentRunTools.AsNoTracking()
                                      join definition in db.AiToolDefinitions.AsNoTracking() on tool.ToolDefinitionHash equals definition.Hash
                                      where tool.RunId == run && tool.Composition == AgentComposition.Main && definition.Kind == AiToolKind.Core
                                          && definition.Name == FileTools.ReturnArtifact
                                      select tool).AnyAsync(cancellationToken);
        var structured = await db.AgentRunCompositions.AsNoTracking().AnyAsync(x => x.RunId == run && x.OutputSchema != null, cancellationToken);
        return
        [
            .. returnsArtifacts ? [AgentRequests.ReturnArtifactRule] : Array.Empty<string>(),
            .. structured ? [AgentRequests.PlainTextRule] : Array.Empty<string>()
        ];
    }

    // At PostgreSQL's microsecond precision, so the journaled deadline equals the stored one.
    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b, DateTimeOffset c)
    {
        var earliest = a < b ? (a < c ? a : c) : (b < c ? b : c);
        return earliest.AddTicks(-(earliest.Ticks % (TimeSpan.TicksPerMillisecond / 1000)));
    }
}
