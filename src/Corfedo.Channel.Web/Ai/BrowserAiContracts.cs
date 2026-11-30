using System.Text.Json;
using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of the run watch and run actions. Enum values use the journal's snake_case names, so snapshot and event payloads agree.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAgentRunFrameKind>))]
public enum BrowserAgentRunFrameKind
{
    [JsonStringEnumMemberName("snapshot")] Snapshot,
    [JsonStringEnumMemberName("snapshot_text")] SnapshotText,
    [JsonStringEnumMemberName("snapshot_end")] SnapshotEnd,
    [JsonStringEnumMemberName("event")] Event,
    [JsonStringEnumMemberName("reset")] Reset,
    [JsonStringEnumMemberName("heartbeat")] Heartbeat
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAgentRunStatus>))]
public enum BrowserAgentRunStatus
{
    [JsonStringEnumMemberName("queued")] Queued,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("waiting_for_client")] WaitingForClient,
    [JsonStringEnumMemberName("cancel_requested")] CancelRequested,
    [JsonStringEnumMemberName("terminal")] Terminal
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAgentRunOutcome>))]
public enum BrowserAgentRunOutcome
{
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("completed_budget_limited")] CompletedBudgetLimited,
    [JsonStringEnumMemberName("completed_truncated")] CompletedTruncated,
    [JsonStringEnumMemberName("completed_deadline_limited")] CompletedDeadlineLimited,
    [JsonStringEnumMemberName("limit_reached")] LimitReached,
    [JsonStringEnumMemberName("cost_cap_reached")] CostCapReached,
    [JsonStringEnumMemberName("structured_output_invalid")] StructuredOutputInvalid,
    [JsonStringEnumMemberName("context_exhausted")] ContextExhausted,
    [JsonStringEnumMemberName("recovery_exhausted")] RecoveryExhausted,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("cancelled")] Cancelled
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAgentRunResetReason>))]
public enum BrowserAgentRunResetReason
{
    [JsonStringEnumMemberName("below_replay_floor")] BelowReplayFloor,
    [JsonStringEnumMemberName("too_far_behind")] TooFarBehind,
    [JsonStringEnumMemberName("ahead_of_journal")] AheadOfJournal,
    [JsonStringEnumMemberName("gap")] Gap
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAgentWaitKind>))]
public enum BrowserAgentWaitKind
{
    [JsonStringEnumMemberName("subagent")] Subagent,
    [JsonStringEnumMemberName("client_tool")] ClientTool
}

/// <summary>
/// One server-sent event of a run watch. A snapshot is a <c>snapshot</c> frame, <c>snapshot_text</c> frames and a <c>snapshot_end</c>
/// frame (SSE event <c>snapshot</c>, the end frame's id is its through sequence); an <c>event</c> frame's id is its sequence; a
/// <c>reset</c> precedes a snapshot that replaces the reader's state; <c>heartbeat</c> frames carry the last committed sequence.
/// </summary>
public sealed record BrowserAgentRunFrame
{
    public required BrowserAgentRunFrameKind Kind { get; init; }
    public BrowserAgentRunSnapshot? Snapshot { get; init; }
    public BrowserAgentRunText? Text { get; init; }
    public long? ThroughSequence { get; init; }
    public BrowserAgentRunEvent? Event { get; init; }
    public BrowserAgentRunResetReason? ResetReason { get; init; }
    public long? LastCommittedSequence { get; init; }
}

public sealed record BrowserAgentRunSnapshot
{
    public required long ThroughSequence { get; init; }
    public required BrowserAgentRunStatus Status { get; init; }
    public BrowserAgentRunOutcome? Outcome { get; init; }
    public string? FailureCategory { get; init; }
    public required Guid RootAgentInstanceId { get; init; }
    public required IReadOnlyList<BrowserRunTool> Tools { get; init; }
    public required IReadOnlyList<BrowserAgentRunOpenWait> OpenWaits { get; init; }
    public required int CompletedStepNumber { get; init; }
}

public sealed record BrowserAgentRunOpenWait
{
    public required Guid ToolInvocationId { get; init; }
    public required Guid AgentInstanceId { get; init; }
    public required BrowserAgentWaitKind Kind { get; init; }
    public required DateTimeOffset Deadline { get; init; }
    public Guid? ChildInstanceId { get; init; }
    public string? Name { get; init; }
    /// <summary>The model's arguments of a client tool call, as JSON text.</summary>
    public string? Arguments { get; init; }
}

public sealed record BrowserAgentRunText
{
    public required int StepNumber { get; init; }
    public required string Text { get; init; }
}

/// <summary>A journal event; <see cref="Payload"/> is the stored payload, whose <c>kind</c> equals <see cref="Kind"/>.</summary>
public sealed record BrowserAgentRunEvent
{
    public required long Sequence { get; init; }
    public required long ExecutionVersion { get; init; }
    public required string Kind { get; init; }
    public required JsonElement Payload { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserCancelAgentRunOutcome>))]
public enum BrowserCancelAgentRunOutcome
{
    [JsonStringEnumMemberName("requested")] Requested,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
    [JsonStringEnumMemberName("already_ended")] AlreadyEnded
}

public sealed record BrowserAgentRunCancellation
{
    public required BrowserCancelAgentRunOutcome Outcome { get; init; }
}

/// <summary>The caller's result of one client tool call: any JSON value, or an error result.</summary>
public sealed record BrowserClientToolResult
{
    public required Guid ToolInvocationId { get; init; }
    public required JsonElement Result { get; init; }
    public bool IsError { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserClientToolResultOutcome>))]
public enum BrowserClientToolResultOutcome
{
    [JsonStringEnumMemberName("accepted")] Accepted,
    [JsonStringEnumMemberName("already_resolved")] AlreadyResolved,
    [JsonStringEnumMemberName("conflict")] Conflict,
    [JsonStringEnumMemberName("expired")] Expired,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
    [JsonStringEnumMemberName("not_found")] NotFound,
    [JsonStringEnumMemberName("invalid")] Invalid
}

public sealed record BrowserClientToolResultSubmission
{
    public required BrowserClientToolResultOutcome Outcome { get; init; }
}
