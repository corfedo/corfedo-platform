using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using App = Corfedo.Contracts.Ai;

namespace Corfedo.Channel.Api;

/// <summary>
/// Follows one run for a public request and maps its watch to public events, never passing journal payloads through. The stream lives
/// while the credential is valid, at most the maximum stream lifetime, and while its client connection stays current. It ends after
/// <c>run.completed</c>, a snapshot of an ended run, or <c>run.requires_action</c>: the calls the run waits for, read from its open waits
/// when the reader has every event through the sequence the waits reflect. A null item is a heartbeat.
/// </summary>
internal sealed class AiRunReader(IGateway gateway, ClientStreamAdmission admission, InvocationLifetimeOptions lifetime, TimeProvider time,
    Guid run)
{
    public Guid Run => run;

    /// <summary>The last journal sequence the events delivered so far reflect.</summary>
    public long Sequence { get; private set; }

    /// <summary>The run's status as the delivered events last stated it.</summary>
    public AiRunStatus Status { get; private set; } = AiRunStatus.Queued;

    public async IAsyncEnumerable<AiRunEvent?> ReadAsync(long? after, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Sequence = after ?? 0;

        // Null until this reader knows whether the run waits for the client; a known wait is checked again once the reader has every event
        // through the sequence its last check saw.
        bool? waiting = null;
        long? recheck = null;
        App.AgentRunSnapshot? snapshot = null;
        List<App.AgentRunSnapshotText> texts = [];

        await foreach (var frame in ChannelStream.RunAsync(admission.Authority, lifetime, time,
            ct => App.AgentRunWatchResumption.FollowAsync(gateway, new App.WatchAgentRunRequest { RunId = run, AfterSequence = after },
                admission.Authority, time, ct),
            admission.CurrentAsync,
            cancellationToken))
        {
            AiRunEvent? paused = null;
            switch (frame.Kind)
            {
                case App.WatchAgentRunItemKind.Snapshot:
                    (snapshot, texts) = (frame.Snapshot, []);
                    break;
                case App.WatchAgentRunItemKind.SnapshotText:
                    texts.Add(frame.Text!);
                    break;
                case App.WatchAgentRunItemKind.SnapshotEnd:
                    var state = Snapshot(snapshot!, texts);
                    (Sequence, Status) = (snapshot!.ThroughSequence, state.Status);
                    yield return state;
                    if (state.Status == AiRunStatus.Ended) yield break;
                    if (state is { Status: AiRunStatus.WaitingForClient, PendingCalls: [_, ..] calls })
                    {
                        yield return new AiRunRequiresActionEvent { Sequence = ApiNumbers.Format(Sequence), Calls = calls };
                        yield break;
                    }
                    (waiting, recheck) = (state.Status == AiRunStatus.WaitingForClient, null);
                    break;
                case App.WatchAgentRunItemKind.Heartbeat:
                    yield return null;
                    if (waiting != false)
                        (paused, waiting, recheck) = await PausedAsync(cancellationToken);
                    break;
                case App.WatchAgentRunItemKind.Event:
                    var item = frame.Event!;
                    Sequence = item.Sequence;
                    using (var payload = JsonDocument.Parse(item.Payload))
                    {
                        var data = payload.RootElement;
                        if (item.Kind == "run_completed")
                        {
                            var ended = await SnapshotAsync(cancellationToken);
                            var completion = ended.Completion ?? throw new InvalidOperationException("An ended run has a completion.");
                            Status = AiRunStatus.Ended;
                            yield return new AiRunCompletedEvent
                            {
                                Sequence = ApiNumbers.Format(Sequence),
                                Outcome = Snake<AiRunOutcome>(data, "outcome"),
                                FailureCategory = data.TryGetProperty("failureCategory", out var category) ? category.GetString() : null,
                                Answer = AiMapping.Answer(completion),
                                Citations = AiMapping.Citations(completion),
                                Usage = AiMapping.Usage(completion)
                            };
                            yield break;
                        }
                        if (Map(item.Kind, data, frame.RootAgentInstanceId) is { } mapped)
                        {
                            if (mapped is AiRunStatusEvent status)
                                (Status, waiting, recheck) = (status.Status, status.Status == AiRunStatus.WaitingForClient, Sequence);
                            yield return mapped;
                        }
                    }
                    if (waiting == true && recheck == Sequence)
                        (paused, waiting, recheck) = await PausedAsync(cancellationToken);
                    break;
            }

            if (paused is not null)
            {
                yield return paused;
                yield break;
            }
        }
    }

    /// <summary>The run's current state as one snapshot, without following it.</summary>
    public async Task<AiRunSnapshotEvent> ReadSnapshotAsync(CancellationToken cancellationToken)
    {
        App.AgentRunSnapshot? snapshot = null;
        List<App.AgentRunSnapshotText> texts = [];
        await foreach (var frame in gateway.StreamAsync(new App.WatchAgentRunRequest { RunId = run }, admission.Authority, cancellationToken))
        {
            if (frame.Snapshot is { } read) snapshot = read;
            else if (frame.Text is { } text) texts.Add(text);
            else if (frame.Kind == App.WatchAgentRunItemKind.SnapshotEnd) return Snapshot(snapshot!, texts);
        }
        throw new OperationFailure(FailureCode.Internal, "A run watch ends its snapshot.");
    }

    // The run waits for the client when its snapshot says so and reflects no event the reader has not delivered; a snapshot ahead of the
    // reader is checked again once the reader reaches it.
    private async Task<(AiRunEvent? Paused, bool Waiting, long? Recheck)> PausedAsync(CancellationToken cancellationToken)
    {
        var current = await SnapshotAsync(cancellationToken);
        var waiting = current.Status == App.AiRunStatus.WaitingForClient;
        var calls = current.OpenWaits.Where(x => x.Kind == App.AiWaitKind.ClientTool).Select(AiMapping.Call).ToArray();
        if (waiting && current.ThroughSequence <= Sequence && calls.Length > 0)
        {
            Status = AiRunStatus.WaitingForClient;
            return (new AiRunRequiresActionEvent { Sequence = ApiNumbers.Format(Sequence), Calls = calls }, true, null);
        }
        return (null, waiting, waiting ? current.ThroughSequence : null);
    }

    private async Task<App.AgentRunSnapshot> SnapshotAsync(CancellationToken cancellationToken)
    {
        await foreach (var frame in gateway.StreamAsync(new App.WatchAgentRunRequest { RunId = run }, admission.Authority, cancellationToken))
            if (frame.Snapshot is { } snapshot) return snapshot;
        throw new OperationFailure(FailureCode.Internal, "A run watch starts with a snapshot.");
    }

    private AiRunSnapshotEvent Snapshot(App.AgentRunSnapshot snapshot, IReadOnlyList<App.AgentRunSnapshotText> texts) => new()
    {
        RunId = run,
        Sequence = ApiNumbers.Format(snapshot.ThroughSequence),
        Status = AiMapping.ToPublic(snapshot.Status),
        Outcome = snapshot.Outcome is { } outcome ? AiMapping.ToPublic(outcome) : null,
        FailureCategory = snapshot.FailureCategory,
        Answer = snapshot.Completion is { } completion ? AiMapping.Answer(completion) : null,
        Citations = snapshot.Completion is { } cited ? AiMapping.Citations(cited) : null,
        Usage = snapshot.Completion is { } used ? AiMapping.Usage(used) : null,
        Steps = [.. texts.GroupBy(x => x.StepNumber).Select(x => new AiStepText
        {
            Step = x.Key,
            Text = string.Concat(x.Select(y => y.Text)),
            Committed = x.Key <= snapshot.CompletedStepNumber
        })],
        PendingCalls = [.. snapshot.OpenWaits.Where(x => x.Kind == App.AiWaitKind.ClientTool).Select(AiMapping.Call)]
    };

    // Public events of journal kinds; text of subagents is never journaled, steps are the root agent's and tools are core tools at any depth.
    private AiRunEvent? Map(string kind, JsonElement data, Guid? root)
    {
        var sequence = ApiNumbers.Format(Sequence);
        bool Root() => data.GetProperty("agentInstanceId").GetGuid() == root;
        bool Client() => data.TryGetProperty("client", out var client) && client.GetBoolean();
        return kind switch
        {
            "state_changed" when data.GetProperty("status").GetString() != "terminal" =>
                new AiRunStatusEvent { Sequence = sequence, Status = Snake<AiRunStatus>(data, "status") },
            "attempt_started" when data.TryGetProperty("discardedStepNumber", out var step) && step.ValueKind == JsonValueKind.Number =>
                new AiTextDiscardedEvent { Sequence = sequence, Step = step.GetInt32() },
            "text_delta" => new AiTextDeltaEvent
            {
                Sequence = sequence,
                Step = data.GetProperty("stepNumber").GetInt32(),
                Text = data.GetProperty("text").GetString()!
            },
            "step_completed" when Root() => new AiStepCompletedEvent
            {
                Sequence = sequence,
                Step = data.GetProperty("stepNumber").GetInt32(),
                Finish = Snake<AiStepFinish>(data, "finish")
            },
            "tool_started" when !Client() => new AiToolStartedEvent
            {
                Sequence = sequence,
                CallId = data.GetProperty("toolInvocationId").GetGuid(),
                Name = data.GetProperty("name").GetString()!,
                Arguments = data.GetProperty("arguments").GetString()!,
                Subagent = !Root()
            },
            "tool_completed" when !Client() => new AiToolCompletedEvent
            {
                Sequence = sequence,
                CallId = data.GetProperty("toolInvocationId").GetGuid(),
                Subagent = !Root(),
                ErrorCode = data.TryGetProperty("errorCode", out var error) ? error.GetString() : null,
                ResultCount = data.TryGetProperty("resultCount", out var count) && count.ValueKind == JsonValueKind.Number
                    ? count.GetInt32()
                    : null
            },
            "wait_started" when data.GetProperty("waitKind").GetString() == "client_tool" => new AiToolRequestedEvent
            {
                Sequence = sequence,
                CallId = data.GetProperty("toolInvocationId").GetGuid(),
                Name = data.GetProperty("name").GetString()!,
                Arguments = JsonElement.Parse(data.GetProperty("arguments").GetString()!),
                Deadline = data.GetProperty("deadline").GetDateTimeOffset()
            },
            _ => null
        };
    }

    // A journal label in snake case, such as waiting_for_client, as the public label of the same name.
    private static T Snake<T>(JsonElement data, string property) where T : struct, Enum
    {
        var label = new StringBuilder();
        foreach (var part in data.GetProperty(property).GetString()!.Split('_'))
            label.Append(char.ToUpperInvariant(part[0])).Append(part.AsSpan(1));
        return Enum.Parse<T>(label.ToString());
    }
}
