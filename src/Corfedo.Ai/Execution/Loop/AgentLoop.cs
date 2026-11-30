using Corfedo.Ai.Context;
using System.Diagnostics;
using System.Threading.Channels;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Admission;
using Corfedo.Ai.Execution.Claims;
using Corfedo.Ai.Execution.Completion;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Execution.Tools;
using Corfedo.Ai.Execution.Waits;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Ai.Runs;
using Corfedo.Ai.Schemas;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Corfedo.Work;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Corfedo.Ai.Execution.Loop;

/// <summary>
/// The loop of one claimed agent instance over <see cref="IChatClient"/>: admit the model call, build the request from the transcript,
/// stream the call, commit the step, run its core tool calls with bounded concurrency and commit their results, until the model returns no
/// tool calls. Delegate and client tool calls are never run by the loop: the step's commit opens their waits, and once the core results
/// are committed the instance awaits and the attempt ends. Between turns, a request over the context threshold continues in a new segment.
/// With an output schema, the root agent's answer is validated and, if it does not conform, repaired by one more call. Durable changes go
/// through the instance's ordered writer; no transaction spans a provider or tool call. The Corfedo Work hold renews the lease; a lost lease,
/// a cancellation request for the instance, a stopped run or the run deadline cancels the loop.
/// </summary>
public sealed class AgentLoop(OperationInvoker invoker, IAgentModelClients models, AgentTools tools, AgentExecutionOptions options,
    ContextLimits limits, TimeProvider time, ILogger<AgentLoop> logger)
{
    // Awaited: the instance awaits its open waits or was dispatched again; the attempt ended without completing the instance.
    private enum StopReason { None = 0, Lost = 1, RunStopped = 2, Release = 3, Shutdown = 4, Awaited = 5 }

    private sealed record Ending
    {
        public required AgentRunOutcome Outcome { get; init; }
        public string? FailureCategory { get; init; }
        // The last step already ended the instance and its run.
        public bool Committed { get; init; }
    }

    // The instance consumed its reserved final call, and that call never committed its step.
    private const string FinalCallInterrupted = "final_call_interrupted";
    private static readonly TimeSpan DeadlineMargin = TimeSpan.FromSeconds(1);

    public async Task RunAsync(AgentClaim claim, LeaseHold<Guid> hold)
    {
        var fence = claim.Fence;
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(hold.Token);
        var reason = (int)StopReason.None;
        void Stop(StopReason stop)
        {
            Interlocked.CompareExchange(ref reason, (int)stop, (int)StopReason.None);
            try
            {
                execution.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // The deadline stops the loop when it passes, not only at the next write or renewal. The database clock decides; the margin covers
        // a small skew.
        using var deadline = time.CreateTimer(_ => Stop(StopReason.RunStopped), null,
            Max(claim.Deadline - time.GetUtcNow() + DeadlineMargin, TimeSpan.Zero), Timeout.InfiniteTimeSpan);
        var writer = new AgentWriter(invoker, fence, options, time,
            result => Stop(result == AgentWriteResult.RunStopped ? StopReason.RunStopped : StopReason.Lost));

        // The attempt: the instance's ending, or none when the loop was stopped or the attempt is released.
        Ending? ending = null;
        try
        {
            ending = await ExecuteAsync(claim, writer, Stop, execution.Token);
            if (ending is not null) await writer.FlushAsync(execution.Token);
        }
        catch (Exception) when (execution.IsCancellationRequested)
        {
            ending = null;
        }
        catch (Exception error) when (Transient(error))
        {
            logger.AttemptInterrupted(fence.RunId, fence.AgentInstanceId, error);
            Stop(StopReason.Release);
        }
        catch (AgentModelException error)
        {
            logger.InstanceFailed(fence.RunId, fence.AgentInstanceId, error.Category, error);
            ending = new() { Outcome = AgentRunOutcome.Failed, FailureCategory = error.Category };
        }
        catch (Exception error)
        {
            logger.InstanceFailed(fence.RunId, fence.AgentInstanceId, "internal", error);
            ending = new() { Outcome = AgentRunOutcome.Failed, FailureCategory = "internal" };
        }
        finally
        {
            await execution.CancelAsync();
            await writer.DisposeAsync();
        }

        // The hold stopped the loop: a lost lease leaves the instance to the next holder, a cancellation request stops it, and host shutdown
        // releases it; the next claim continues from its last committed step.
        if ((StopReason)reason == StopReason.None && ending is null)
            reason = (int)(hold.StopReason switch
            {
                LeaseStopReason.Lost => StopReason.Lost,
                LeaseStopReason.CancelRequested => StopReason.RunStopped,
                _ => StopReason.Shutdown
            });

        // Past the lease, another executor takes the instance over.
        using var finishing = new CancellationTokenSource(options.Lease);
        try
        {
            if (ending is { Committed: false } && (StopReason)reason == StopReason.None)
            {
                var result = await invoker.InvokeSystemAsync(new CompleteAgentInstance
                {
                    Fence = fence,
                    Outcome = ending.Outcome,
                    FailureCategory = ending.FailureCategory
                }, finishing.Token);
                if (result != AgentWriteResult.Committed)
                    reason = (int)(result == AgentWriteResult.RunStopped ? StopReason.RunStopped : StopReason.Lost);
            }

            switch ((StopReason)reason)
            {
                // An instance a run transition ended gives up its lease. The deadline timer can fire before the database clock passes the
                // deadline; the instance is then released uncounted.
                case StopReason.RunStopped or StopReason.Lost:
                    if (!await invoker.InvokeSystemAsync(new StopAgentInstance { Fence = fence }, finishing.Token))
                        await invoker.InvokeSystemAsync(new ReleaseAgentInstance { Fence = fence, Shutdown = true }, finishing.Token);
                    break;
                case StopReason.Release or StopReason.Shutdown:
                    await invoker.InvokeSystemAsync(
                        new ReleaseAgentInstance { Fence = fence, Shutdown = (StopReason)reason == StopReason.Shutdown }, finishing.Token);
                    break;
            }
        }
        // The hold gives the instance back, or its lease expires and another executor takes it over.
        catch (Exception error)
        {
            logger.FinishFailed(fence.RunId, fence.AgentInstanceId, error);
        }
    }

    private async Task<Ending?> ExecuteAsync(AgentClaim claim, AgentWriter writer, Action<StopReason> stop, CancellationToken cancellationToken)
    {
        var fence = claim.Fence;
        var model = await models.GetAsync(
            new() { TenantId = fence.TenantId, ProviderConnectionId = claim.ProviderConnectionId, Model = claim.Model },
            cancellationToken);

        // The committed transcript with this attempt's entries, which work logs and segments are built from.
        List<AgentTranscriptEntry> transcript = [.. claim.Transcript];
        var history = AgentRequests.Project(claim.SystemPrompt, transcript, model.Reasoning);
        var step = transcript.Select(x => x.StepNumber).DefaultIfEmpty(0).Max();

        // Core calls without a committed result are repeated; delegate and client calls without one still have their open waits.
        var unanswered = AgentRequests.Unanswered(transcript)
            .Select(x => new ToolCall
            {
                Id = x.Call.ToolInvocationId,
                Name = x.Call.ToolName,
                Arguments = x.Call.Arguments,
                Ordinal = x.Ordinal,
                Step = x.Call.StepNumber
            })
            .ToArray();
        var repeated = unanswered.Where(x => Kind(claim, x.Name) == ToolInvocationKind.Core).ToArray();
        if (repeated.Length > 0) AddResults(history, transcript, await RunToolsAsync(claim, writer, repeated, cancellationToken));
        if (repeated.Length < unanswered.Length) return await AwaitAsync(fence, writer, stop, cancellationToken);

        var declarations = claim.Tools.Select(AgentRequests.Declaration).ToArray<AITool>();
        var maximumOutput = Math.Min(claim.OutputTokensPerCall, model.Facts.MaximumOutputTokens);
        var threshold = limits.Threshold(model.Facts.ContextWindow, claim.ContextThresholdPercent, maximumOutput);

        // The root agent's answer conforms to the run's output schema. Where the model supports it, the final and repair calls, which cannot
        // call tools, are natively constrained; other calls are not, so the model can still call tools and write between them. An answer that
        // does not conform is repaired once; a committed answer step without an ending is one awaiting its repair.
        using var schema = claim.OutputSchema is { } text ? RunSchema.Compile(text, "The output schema") : null;
        var format = schema is not null && model.Facts.StructuredOutput ? AgentRequests.ResponseFormat(claim.OutputSchema!) : null;
        var repair = schema is not null && AgentRequests.LastAnswer(transcript) is { } pending ? schema.Errors(pending) : null;

        // Input of the next call: the provider's total input of the previous call plus an estimate of the messages added since; the first
        // call of an attempt or a segment is estimated in full.
        long? previousInput = null;
        var previousMessages = 0;
        while (true)
        {
            // The previous step, which settles its call, commits before the next call is admitted.
            await writer.FlushAsync(cancellationToken);
            var estimate = previousInput is { } input
                ? input + AgentRequests.EstimateTokens(history.Skip(previousMessages), [])
                : AgentRequests.EstimateTokens(history, declarations);

            // Every result of the turn is in; a request over the threshold continues in a new segment.
            if (estimate > threshold)
            {
                if (AgentSegments.Render(claim.SystemPrompt, declarations, transcript, threshold) is not { } segment)
                    return new() { Outcome = AgentRunOutcome.ContextExhausted, FailureCategory = AgentSegments.ContextExhausted };
                await writer.WriteAsync(new AgentSegmentWrite { StepNumber = step, Text = segment }, cancellationToken);
                transcript.AddRange([
                    new TranscriptSegmentStarted { StepNumber = step },
                    new TranscriptUserInput { StepNumber = step, Text = segment }
                ]);
                history = AgentRequests.Project(claim.SystemPrompt, transcript, model.Reasoning);
                previousInput = null;
                estimate = AgentRequests.EstimateTokens(history, declarations);
            }

            // Admission decides whether the call runs, and whether it is the final or a repair call.
            var admission = await invoker.InvokeSystemAsync(new AdmitModelCall
            {
                Fence = fence,
                StepNumber = step + 1,
                Model = claim.Model,
                ProviderConnectionId = claim.ProviderConnectionId,
                EstimatedInputTokens = estimate,
                MaximumOutputTokens = maximumOutput,
                Repair = repair is not null
            }, cancellationToken);
            switch (admission.Decision)
            {
                case ModelCallDecision.Lost:
                    stop(StopReason.Lost);
                    return null;
                case ModelCallDecision.RunStopped:
                    stop(StopReason.RunStopped);
                    return null;
                case ModelCallDecision.FinalCallSpent:
                    return new() { Outcome = AgentRunOutcome.Failed, FailureCategory = FinalCallInterrupted };
                case ModelCallDecision.LimitReached:
                    return new() { Outcome = AgentRunOutcome.LimitReached };
                case ModelCallDecision.CostCapReached:
                    return new() { Outcome = AgentRunOutcome.CostCapReached };
                case ModelCallDecision.RepairUnavailable:
                    return new() { Outcome = AgentRunOutcome.StructuredOutputInvalid, FailureCategory = RunTransitions.StructuredOutputInvalid };
            }

            var final = admission.Decision == ModelCallDecision.Final;
            var repairing = admission.Decision == ModelCallDecision.Repair;
            step++;
            var chat = new ChatOptions
            {
                ModelId = claim.Model,
                MaxOutputTokens = maximumOutput,
                Tools = declarations,
                AllowMultipleToolCalls = true,
                ResponseFormat = final || repairing ? format : null,
                // The final and repair calls keep the tool definitions, so the cached prefix stays valid, and allow no call.
                ToolMode = final || repairing ? ChatToolMode.None : ChatToolMode.Auto
            };
            List<ChatMessage> request = final ? [.. history, new ChatMessage(ChatRole.User, AgentRequests.FinalCallNote)]
                : repairing ? [.. history, new ChatMessage(ChatRole.User, AgentRequests.RepairNote(repair!))]
                : history;
            var stepNumber = step;
            var response = await model.StreamAsync(request, chat, async delta =>
            {
                if (claim.Root) await writer.WriteAsync(new AgentTextWrite { StepNumber = stepNumber, Text = delta }, cancellationToken);
            }, cancellationToken);
            (previousInput, previousMessages) = (response.Usage.InputTokens, history.Count);

            // A final or repair call runs no tools, whatever the model returns.
            var content = Content(claim, model, response.Parts.Where(x => !(final || repairing) || x is not AgentToolCallPart));
            var invocations = content.OfType<AgentToolCallWrite>().ToArray();
            var finish = invocations.Length > 0 ? AgentStepFinish.ToolCalls
                : response.Finish == ChatFinishReason.Length ? AgentStepFinish.Length
                : AgentStepFinish.Stop;
            AgentRunOutcome? outcome = invocations.Length > 0 ? null
                : final ? AgentRunOutcome.CompletedBudgetLimited
                : finish == AgentStepFinish.Length ? AgentRunOutcome.CompletedTruncated
                : AgentRunOutcome.Completed;

            // An answer that does not conform is repaired by the next call; a repaired one that still does not ends the run.
            repair = outcome is not null && schema?.Errors(string.Concat(content.OfType<AgentStepText>().Select(x => x.Text))) is { } errors
                ? errors
                : null;
            if (repair is not null) outcome = repairing ? AgentRunOutcome.StructuredOutputInvalid : null;
            await writer.WriteAsync(new AgentStepWrite
            {
                CallId = admission.CallId,
                StepNumber = step,
                Content = content,
                Finish = finish,
                Outcome = outcome,
                Usage = response.Usage,
                ReportedCost = response.ReportedCost
            }, cancellationToken);
            // The step that ends the instance commits with its ending; a crash before that commit repeats the call.
            if (outcome is { } ending) return new() { Outcome = ending, Committed = true };

            // Gateway admits a tool call only for a committed started invocation of the run.
            await writer.FlushAsync(cancellationToken);
            // As the projection does, a step without content adds no message.
            if (content.Length > 0) history.Add(new ChatMessage(ChatRole.Assistant, [.. content.Select(AgentRequests.Content)]));
            transcript.AddRange(content.Select(x => Entry(x, stepNumber)));
            var core = invocations
                .Select((x, ordinal) => (Call: x, Ordinal: ordinal))
                .Where(x => x.Call.Kind == ToolInvocationKind.Core)
                .Select(x => new ToolCall
                {
                    Id = x.Call.ToolInvocationId,
                    Name = x.Call.Name,
                    Arguments = x.Call.Arguments,
                    Ordinal = x.Ordinal,
                    Step = step
                })
                .ToArray();
            if (core.Length > 0) AddResults(history, transcript, await RunToolsAsync(claim, writer, core, cancellationToken));
            if (core.Length < invocations.Length) return await AwaitAsync(fence, writer, stop, cancellationToken);
        }
    }

    // The wait calls' results reach the transcript when their waits resolve; the next attempt sends every result of the turn together.
    private async Task<Ending?> AwaitAsync(AgentFence fence, AgentWriter writer, Action<StopReason> stop, CancellationToken cancellationToken)
    {
        await writer.FlushAsync(cancellationToken);
        stop(await invoker.InvokeSystemAsync(new AwaitAgentInstance { Fence = fence }, cancellationToken) switch
        {
            AgentAwaitResult.Lost => StopReason.Lost,
            AgentAwaitResult.RunStopped => StopReason.RunStopped,
            _ => StopReason.Awaited
        });
        return null;
    }

    // Delegate and client calls wait; a name the run does not offer is a core call, which the tools answer as unavailable.
    private static ToolInvocationKind Kind(AgentClaim claim, string name) => claim.Tools.FirstOrDefault(x => x.Name == name) switch
    {
        { Kind: AiToolKind.Client } => ToolInvocationKind.Client,
        { Name: CoreTools.Delegate } => ToolInvocationKind.Delegate,
        _ => ToolInvocationKind.Core
    };

    private static void AddResults(List<ChatMessage> history, List<AgentTranscriptEntry> transcript, ToolResult[] results)
    {
        AgentRequests.AddResults(history, results.Select(x => new FunctionResultContent(AgentRequests.CallId(x.Call.Id), x.Content)));
        transcript.AddRange(results.Select(x => new TranscriptToolResult
        {
            ToolInvocationId = x.Call.Id,
            StepNumber = x.Call.Step,
            Content = x.Content,
            IsError = x.Error
        }));
    }

    private static AgentTranscriptEntry Entry(AgentStepContent content, int step) => content switch
    {
        AgentStepText text => new TranscriptAssistantText { StepNumber = step, Text = text.Text },
        AgentStepReasoning reasoning => new TranscriptReasoning
        {
            StepNumber = step,
            Provider = reasoning.Provider,
            Endpoint = reasoning.Endpoint,
            Model = reasoning.Model,
            Continuation = reasoning.Continuation
        },
        AgentToolCallWrite call => new TranscriptToolCall
        {
            StepNumber = step,
            ToolInvocationId = call.ToolInvocationId,
            ToolName = call.Name,
            Arguments = call.Arguments
        },
        _ => throw new InvalidOperationException($"Unknown step content {content.GetType().Name}.")
    };

    // The step content of a response: tool calls get their invocation IDs and kinds, and reasoning carries the scope it is bound to.
    private static AgentStepContent[] Content(AgentClaim claim, AgentModel model, IEnumerable<AgentModelPart> parts) =>
    [
        .. parts.Select<AgentModelPart, AgentStepContent?>(part => part switch
        {
            AgentTextPart text => new AgentStepText { Text = text.Text },
            AgentReasoningPart reasoning when model.Reasoning is { } scope => new AgentStepReasoning
            {
                Provider = scope.Provider,
                Endpoint = scope.Endpoint,
                Model = scope.Model,
                Continuation = reasoning.Continuation
            },
            AgentToolCallPart call => new AgentToolCallWrite
            {
                ToolInvocationId = Guid.NewGuid(),
                Name = call.Name,
                Arguments = call.Arguments,
                Kind = Kind(claim, call.Name)
            },
            _ => null
        }).OfType<AgentStepContent>()
    ];

    // Runs the calls in parallel with bounded concurrency; calls at or beyond the per-response limit, by their position in the step, are not
    // run. Each result is committed as it completes; they are returned in call order.
    private readonly record struct ToolCall
    {
        public required Guid Id { get; init; }
        public required string Name { get; init; }
        public required string Arguments { get; init; }
        public required int Ordinal { get; init; }
        public required int Step { get; init; }
    }

    private readonly record struct ToolResult
    {
        public required ToolCall Call { get; init; }
        public required string Content { get; init; }
        public required bool Error { get; init; }
    }

    private async Task<ToolResult[]> RunToolsAsync(AgentClaim claim, AgentWriter writer, IReadOnlyList<ToolCall> calls,
        CancellationToken cancellationToken)
    {
        using var concurrency = new SemaphoreSlim(options.ToolConcurrency);
        return await Task.WhenAll(calls.Select(async call =>
        {
            await concurrency.WaitAsync(cancellationToken);
            try
            {
                var started = Stopwatch.GetTimestamp();
                var outcome = call.Ordinal < claim.ToolCallsPerResponse
                    ? await tools.ExecuteAsync(claim, call.Id, call.Name, call.Arguments, cancellationToken)
                    : AgentTools.OverLimit(claim.ToolCallsPerResponse);
                await writer.WriteAsync(new AgentToolResultWrite
                {
                    ToolInvocationId = call.Id,
                    Content = outcome.Content,
                    ErrorCode = outcome.ErrorCode,
                    ResultCount = outcome.ResultCount,
                    DurationMilliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    Evidence = outcome.Evidence
                }, cancellationToken);
                return new ToolResult { Call = call, Content = outcome.Content, Error = outcome.ErrorCode is not null };
            }
            finally
            {
                concurrency.Release();
            }
        }));
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static bool Transient(Exception error) => error switch
    {
        // A failed writer closes its queue with the failure.
        ChannelClosedException { InnerException: { } inner } => Transient(inner),
        AgentModelException model => model.Transient,
        OperationFailure { Code: FailureCode.Unavailable or FailureCode.DeadlineExceeded or FailureCode.ResourceExhausted } => true,
        NpgsqlException { IsTransient: true } or TimeoutException or HttpRequestException => true,
        _ => false
    };
}

internal static partial class AgentLoopLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent instance {Instance} of run {Run} stopped after a transient failure and is released for recovery.")]
    internal static partial void AttemptInterrupted(this ILogger logger, Guid run, Guid instance, Exception error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Agent instance {Instance} of run {Run} failed ({Category}).")]
    internal static partial void InstanceFailed(this ILogger logger, Guid run, Guid instance, string category, Exception error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent instance {Instance} of run {Run} could not record its end; it is recovered by its next claim.")]
    internal static partial void FinishFailed(this ILogger logger, Guid run, Guid instance, Exception error);
}
