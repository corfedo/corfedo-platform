using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Ai;

/// <summary>
/// Follows the journal of one of the actor's runs. Without a cursor the stream starts with a snapshot through a sequence and continues
/// after it; with one it replays the later events contiguously. A cursor below the run's replay floor, more than the replay window behind
/// or ahead of the journal, or a gap in the journal, receives a reset followed by a snapshot. The stream ends after the run's terminal
/// event, and heartbeats carry the last committed sequence while nothing is new. A cursor grants nothing: each page is authorized again.
/// Closing the stream ends this subscription only, never the run. Through an integration it follows only runs started through the same
/// installation, while the installation is active.
/// </summary>
[Operation("ai.runs.watch", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.Integrations)]
[RequiresTenant(TenantPermissions.ConversationsRead)]
[MessagePackObject]
public sealed record WatchAgentRunRequest : IStreamOperation<WatchAgentRunItem>
{
    [Key(0)] public required Guid RunId { get; init; }
    /// <summary>The last sequence the caller holds; null starts with a snapshot.</summary>
    [Key(1)] public long? AfterSequence { get; init; }

    public void Validate()
    {
        if (RunId == Guid.Empty || AfterSequence < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A run watch names its run, and a cursor is not negative.");
    }
}

public enum WatchAgentRunItemKind { Snapshot = 0, SnapshotText = 1, SnapshotEnd = 2, Event = 3, Reset = 4, Heartbeat = 5 }

/// <summary>
/// One frame of a run watch. A snapshot is a <see cref="WatchAgentRunItemKind.Snapshot"/> frame, text frames of at most 32,768 UTF-16 code
/// units and a <see cref="WatchAgentRunItemKind.SnapshotEnd"/> frame with the sequence it reflects; a reset frame precedes the snapshot that
/// replaces the reader's state.
/// </summary>
[MessagePackObject]
public sealed record WatchAgentRunItem
{
    [Key(0)] public required WatchAgentRunItemKind Kind { get; init; }
    [Key(1)] public AgentRunSnapshot? Snapshot { get; init; }
    [Key(2)] public AgentRunSnapshotText? Text { get; init; }
    /// <summary>The sequence a snapshot reflects, on reset and snapshot end frames.</summary>
    [Key(3)] public long? ThroughSequence { get; init; }
    [Key(4)] public AgentRunEvent? Event { get; init; }
    [Key(5)] public AgentRunResetReason? ResetReason { get; init; }
    /// <summary>The run's last committed sequence, on heartbeat frames.</summary>
    [Key(6)] public long? LastCommittedSequence { get; init; }
    /// <summary>The run's root agent instance, on event frames, so a reader that resumes after a cursor tells root and subagent events apart.</summary>
    [Key(7)] public Guid? RootAgentInstanceId { get; init; }
}

public enum AiRunStatus { Queued = 0, Running = 1, WaitingForClient = 2, CancelRequested = 3, Terminal = 4 }

public enum AiRunOutcome
{
    Completed = 0,
    CompletedBudgetLimited = 1,
    CompletedTruncated = 2,
    CompletedDeadlineLimited = 3,
    LimitReached = 4,
    CostCapReached = 5,
    StructuredOutputInvalid = 6,
    ContextExhausted = 7,
    RecoveryExhausted = 8,
    Failed = 9,
    Cancelled = 10
}

// BelowReplayFloor: the events after the cursor may be purged. TooFarBehind: more than the replay window. AheadOfJournal: the cursor
// names no committed event. Gap: the journal after the cursor is not contiguous.
public enum AgentRunResetReason { BelowReplayFloor = 0, TooFarBehind = 1, AheadOfJournal = 2, Gap = 3 }

/// <summary>
/// The run's state through <see cref="ThroughSequence"/>: its status and outcome, its root agent instance, its tool invocations so far and
/// the open waits, with the name and arguments of each client tool call the caller is asked to answer; an ended run's completion.
/// </summary>
[MessagePackObject]
public sealed record AgentRunSnapshot
{
    [Key(0)] public required long ThroughSequence { get; init; }
    [Key(1)] public required AiRunStatus Status { get; init; }
    [Key(2)] public AiRunOutcome? Outcome { get; init; }
    [Key(3)] public string? FailureCategory { get; init; }
    [Key(4)] public required Guid RootAgentInstanceId { get; init; }
    [Key(5)] public IReadOnlyList<AiRunTool> Tools { get; init; } = [];
    [Key(6)] public IReadOnlyList<AgentRunOpenWait> OpenWaits { get; init; } = [];
    /// <summary>The root agent's last committed step; text of later steps is still streaming and superseded by a new attempt.</summary>
    [Key(7)] public required int CompletedStepNumber { get; init; }
    /// <summary>The answer, citations and usage of an ended run; null while it runs.</summary>
    [Key(8)] public AiRunCompletion? Completion { get; init; }
}

/// <summary>
/// The authoritative result of an ended run. <see cref="Answer"/> is the root agent's final answer for the completed outcomes, including the
/// limited ones, and null for every other outcome; with an output schema it is the JSON text of the validated value. <see cref="Citations"/>
/// are the things the answer cites, under their citation keys.
/// </summary>
[MessagePackObject]
public sealed record AiRunCompletion
{
    [Key(0)] public string? Answer { get; init; }
    /// <summary>Whether the run answered with an output schema.</summary>
    [Key(1)] public required bool Structured { get; init; }
    [Key(2)] public required IReadOnlyList<AiConversationEvidence> Citations { get; init; }
    [Key(3)] public required AiRunUsage Usage { get; init; }
}

/// <summary>
/// The model calls of a run and their token usage, with the cost of settled calls (<see cref="ReportedCost"/>, reported by the provider or
/// priced from reported tokens) apart from the estimates charged for interrupted calls whose usage was never reported.
/// </summary>
[MessagePackObject]
public sealed record AiRunUsage
{
    [Key(0)] public required long InputTokens { get; init; }
    [Key(1)] public required long OutputTokens { get; init; }
    [Key(2)] public required long CachedInputTokens { get; init; }
    [Key(3)] public required int ModelCalls { get; init; }
    [Key(4)] public required decimal ReportedCost { get; init; }
    [Key(5)] public required decimal EstimatedCost { get; init; }
}

public enum AiWaitKind { Subagent = 0, ClientTool = 1 }

[MessagePackObject]
public sealed record AgentRunOpenWait
{
    [Key(0)] public required Guid ToolInvocationId { get; init; }
    [Key(1)] public required Guid AgentInstanceId { get; init; }
    [Key(2)] public required AiWaitKind Kind { get; init; }
    [Key(3)] public required DateTimeOffset Deadline { get; init; }
    [Key(4)] public Guid? ChildInstanceId { get; init; }
    /// <summary>The client tool's name and the model's arguments as JSON; set for client tool waits.</summary>
    [Key(5)] public string? Name { get; init; }
    [Key(6)] public string? Arguments { get; init; }
}

/// <summary>Root agent answer text of one step in a snapshot: committed steps, then the streamed text of the current step.</summary>
[MessagePackObject]
public sealed record AgentRunSnapshotText
{
    [Key(0)] public required int StepNumber { get; init; }
    [Key(1)] public required string Text { get; init; }
}

/// <summary>A committed journal event: its sequence, the execution version that wrote it, its kind and its stored JSON payload.</summary>
[MessagePackObject]
public sealed record AgentRunEvent
{
    [Key(0)] public required long Sequence { get; init; }
    [Key(1)] public required long ExecutionVersion { get; init; }
    /// <summary>The payload's discriminator, such as <c>text_delta</c> or <c>run_completed</c>.</summary>
    [Key(2)] public required string Kind { get; init; }
    [Key(3)] public required string Payload { get; init; }
}
