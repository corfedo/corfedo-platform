using System.Text.Json;
using System.Text.Json.Serialization;

namespace Corfedo.Channel.Api;

// One server-sent event of a run; the SSE event name equals type. Events derived from the run's journal carry its sequence, which is also the
// SSE id and the cursor of a reattach.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AiRunStartedEvent), "run.started")]
[JsonDerivedType(typeof(AiRunSnapshotEvent), "run.snapshot")]
[JsonDerivedType(typeof(AiRunStatusEvent), "run.status")]
[JsonDerivedType(typeof(AiTextDeltaEvent), "text.delta")]
[JsonDerivedType(typeof(AiTextDiscardedEvent), "text.discarded")]
[JsonDerivedType(typeof(AiStepCompletedEvent), "step.completed")]
[JsonDerivedType(typeof(AiToolStartedEvent), "tool.started")]
[JsonDerivedType(typeof(AiToolCompletedEvent), "tool.completed")]
[JsonDerivedType(typeof(AiToolRequestedEvent), "tool.requested")]
[JsonDerivedType(typeof(AiRunRequiresActionEvent), "run.requires_action")]
[JsonDerivedType(typeof(AiToolResultsOutcomesEvent), "tool_results.outcomes")]
[JsonDerivedType(typeof(AiRunCompletedEvent), "run.completed")]
[JsonDerivedType(typeof(AiRunErrorEvent), "error")]
public abstract record AiRunEvent;

public sealed record AiRunStartedEvent : AiRunEvent
{
    public required Guid RunId { get; init; }
    public required Guid ConversationId { get; init; }
    public required Guid MessageId { get; init; }
    public required Guid ProfileId { get; init; }
}

// The run's state through sequence, replacing the reader's: text it holds that the snapshot lacks for the same step is discarded. A
// snapshot of an ended run carries its outcome, answer, citations and usage and completes the run for the reader.
public sealed record AiRunSnapshotEvent : AiRunEvent
{
    public required Guid RunId { get; init; }
    public required string Sequence { get; init; }
    public required AiRunStatus Status { get; init; }
    public AiRunOutcome? Outcome { get; init; }
    public string? FailureCategory { get; init; }
    public JsonElement? Answer { get; init; }
    public IReadOnlyDictionary<string, AiCitation>? Citations { get; init; }
    public AiUsage? Usage { get; init; }
    public required IReadOnlyList<AiStepText> Steps { get; init; }
    public required IReadOnlyList<AiToolCall> PendingCalls { get; init; }
}

public sealed record AiRunStatusEvent : AiRunEvent
{
    public required string Sequence { get; init; }
    public required AiRunStatus Status { get; init; }
}

// Provisional text of the root agent's step; the answer is in run.completed.
public sealed record AiTextDeltaEvent : AiRunEvent
{
    public required string Sequence { get; init; }
    public required int Step { get; init; }
    public required string Text { get; init; }
}

// The text received so far of this step and every later one is void.
public sealed record AiTextDiscardedEvent : AiRunEvent
{
    public required string Sequence { get; init; }
    public required int Step { get; init; }
}

public enum AiStepFinish { Stop, ToolCalls, Length }

public sealed record AiStepCompletedEvent : AiRunEvent
{
    public required string Sequence { get; init; }
    public required int Step { get; init; }
    public required AiStepFinish Finish { get; init; }
}

// A core tool call started, at any depth; arguments are shortened for display.
public sealed record AiToolStartedEvent : AiRunEvent
{
    public required string Sequence { get; init; }
    public required Guid CallId { get; init; }
    public required string Name { get; init; }
    public required string Arguments { get; init; }
    public required bool Subagent { get; init; }
}

public sealed record AiToolCompletedEvent : AiRunEvent
{
    public required string Sequence { get; init; }
    public required Guid CallId { get; init; }
    public required bool Subagent { get; init; }
    public string? ErrorCode { get; init; }
    public int? ResultCount { get; init; }
}

// The model called a client tool. Informational: the calls to run are those of run.requires_action.
public sealed record AiToolRequestedEvent : AiRunEvent
{
    public required string Sequence { get; init; }
    public required Guid CallId { get; init; }
    public required string Name { get; init; }
    public required JsonElement Arguments { get; init; }
    public required DateTimeOffset Deadline { get; init; }
}

// The run waits for the client: the client tool calls whose waits are open now. The stream ends.
public sealed record AiRunRequiresActionEvent : AiRunEvent
{
    public required string Sequence { get; init; }
    public required IReadOnlyList<AiToolCall> Calls { get; init; }
}

// The first event of a tool-result response: the run the calls belong to and one outcome per submitted call.
public sealed record AiToolResultsOutcomesEvent : AiRunEvent
{
    public required Guid RunId { get; init; }
    public required IReadOnlyList<AiToolResultStatus> Outcomes { get; init; }
}

// The run ended. The answer is present for the completed outcomes: Markdown text, or the JSON value when an output schema was given.
public sealed record AiRunCompletedEvent : AiRunEvent
{
    public required string Sequence { get; init; }
    public required AiRunOutcome Outcome { get; init; }
    public string? FailureCategory { get; init; }
    public JsonElement? Answer { get; init; }
    public required IReadOnlyDictionary<string, AiCitation> Citations { get; init; }
    public required AiUsage Usage { get; init; }
}

// The stream failed and ends. credential_expired is retryable: refresh the credential and reattach after the last sequence.
public sealed record AiRunErrorEvent : AiRunEvent
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public required bool Retryable { get; init; }
}
