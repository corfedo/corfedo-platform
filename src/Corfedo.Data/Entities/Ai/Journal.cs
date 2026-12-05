using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Corfedo.Data.Entities.Ai;

/// <summary>Stored discriminators of journal events. Values are stable and never reused.</summary>
public enum AgentEventKind : short
{
    StateChanged = 1, AttemptStarted = 2, TextDelta = 3, StepCompleted = 4, ToolStarted = 5, ToolCompleted = 6, RunCompleted = 7, WaitStarted = 8
}

/// <summary>One committed, externally visible journal event of a run; <c>(RunId, Sequence)</c> is contiguous from 1.</summary>
public sealed class AgentStreamEvent
{
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public long Sequence { get; set; }
    public long ExecutionVersion { get; set; }
    public AgentEventKind Kind { get; private set; }
    public short SchemaVersion { get; private set; }
    public AgentEventPayload Payload
    {
        get;
        set { field = value; Kind = value.Kind; SchemaVersion = AgentEventPayloads.SchemaVersion; }
    } = null!;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// The typed payload of a journal event, stored as the serializer's JSON text with its <c>kind</c> discriminator first, so readers can
/// pass the stored text on unchanged.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(RunStateChangedEvent), "state_changed")]
[JsonDerivedType(typeof(AttemptStartedEvent), "attempt_started")]
[JsonDerivedType(typeof(TextDeltaEvent), "text_delta")]
[JsonDerivedType(typeof(StepCompletedEvent), "step_completed")]
[JsonDerivedType(typeof(ToolStartedEvent), "tool_started")]
[JsonDerivedType(typeof(ToolCompletedEvent), "tool_completed")]
[JsonDerivedType(typeof(RunCompletedEvent), "run_completed")]
[JsonDerivedType(typeof(WaitStartedEvent), "wait_started")]
public abstract record AgentEventPayload
{
    [JsonIgnore] public abstract AgentEventKind Kind { get; }
}

public enum AgentRunStatus { Queued = 0, Running = 1, WaitingForClient = 2, CancelRequested = 3, Terminal = 4 }

/// <summary>The run's derived status changed in the transaction that commits this event.</summary>
public sealed record RunStateChangedEvent : AgentEventPayload
{
    [JsonIgnore] public override AgentEventKind Kind => AgentEventKind.StateChanged;
    public required AgentRunStatus Status { get; init; }
    public AgentRunOutcome? Outcome { get; init; }
}

/// <summary>
/// An agent instance started a new attempt; text deltas of its earlier attempts' incomplete steps are superseded. For the root agent,
/// <see cref="DiscardedStepNumber"/> is the first step whose streamed text the attempt supersedes, and null when no text of an uncommitted
/// step was streamed since its previous attempt started, as after a wait.
/// </summary>
public sealed record AttemptStartedEvent : AgentEventPayload
{
    [JsonIgnore] public override AgentEventKind Kind => AgentEventKind.AttemptStarted;
    public required Guid AgentInstanceId { get; init; }
    public required int AttemptNumber { get; init; }
    public int? DiscardedStepNumber { get; init; }
}

/// <summary>Streamed answer text of the root agent's current step, at most 32,768 UTF-16 code units per event.</summary>
public sealed record TextDeltaEvent : AgentEventPayload
{
    public const int MaximumLength = 32 * 1024;
    [JsonIgnore] public override AgentEventKind Kind => AgentEventKind.TextDelta;
    public required int StepNumber { get; init; }
    public required string Text { get; init; }
}

public enum AgentStepFinish { Stop = 0, ToolCalls = 1, Length = 2 }

/// <summary>A model call's step committed with its assistant text and tool calls.</summary>
public sealed record StepCompletedEvent : AgentEventPayload
{
    [JsonIgnore] public override AgentEventKind Kind => AgentEventKind.StepCompleted;
    public required Guid AgentInstanceId { get; init; }
    public required int StepNumber { get; init; }
    public required AgentStepFinish Finish { get; init; }
    public required int ToolCallCount { get; init; }
}

/// <summary>
/// A tool call of a committed step started, with the model's arguments as JSON text, shortened for display. <see cref="Client"/> marks a call
/// of a client tool, which the caller runs.
/// </summary>
public sealed record ToolStartedEvent : AgentEventPayload
{
    [JsonIgnore] public override AgentEventKind Kind => AgentEventKind.ToolStarted;
    public required Guid AgentInstanceId { get; init; }
    public required Guid ToolInvocationId { get; init; }
    public required string Name { get; init; }
    public required string Arguments { get; init; }
    public bool Client { get; init; }
}

/// <summary>A tool call ended with its result count or error code; <see cref="Client"/> marks a call of a client tool.</summary>
public sealed record ToolCompletedEvent : AgentEventPayload
{
    [JsonIgnore] public override AgentEventKind Kind => AgentEventKind.ToolCompleted;
    public required Guid AgentInstanceId { get; init; }
    public required Guid ToolInvocationId { get; init; }
    public bool Client { get; init; }
    public int? ResultCount { get; init; }
    public string? ErrorCode { get; init; }
    public required long DurationMilliseconds { get; init; }
    public IReadOnlyList<ToolEvidenceEntry> Evidence { get; init; } = [];
}

/// <summary>
/// One evidence item of a completed tool call, so readers resolve its citation key while the run streams: the thing with its repository's
/// canonical name, unless it is an advisory, and the lines the result showed.
/// </summary>
public sealed record ToolEvidenceEntry
{
    public required string Key { get; init; }
    public required EvidenceKind Kind { get; init; }
    // Null for an advisory.
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long? RepositoryId { get; init; }
    public string? RepositoryName { get; init; }
    public string? Revision { get; init; }
    public string? Path { get; init; }
    public string? AdvisoryId { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long? FindingId { get; init; }
    public IReadOnlyList<EvidenceLines> Lines { get; init; } = [];
}

public enum AgentWaitKind { Subagent = 0, ClientTool = 1 }

/// <summary>
/// A tool call of an instance waits for a subagent or for the caller until its deadline. A client tool wait carries the call the caller
/// runs: the tool name and the model's arguments, which the caller answers under the invocation ID.
/// </summary>
public sealed record WaitStartedEvent : AgentEventPayload
{
    [JsonIgnore] public override AgentEventKind Kind => AgentEventKind.WaitStarted;
    public required Guid AgentInstanceId { get; init; }
    public required Guid ToolInvocationId { get; init; }
    public required AgentWaitKind WaitKind { get; init; }
    public required DateTimeOffset Deadline { get; init; }
    public Guid? ChildInstanceId { get; init; }
    public string? Name { get; init; }
    public string? Arguments { get; init; }
}

/// <summary>
/// The run's terminal event: its outcome, a failure category when it failed, and the citation keys of the answer that resolve to no
/// evidence of the run.
/// </summary>
public sealed record RunCompletedEvent : AgentEventPayload
{
    [JsonIgnore] public override AgentEventKind Kind => AgentEventKind.RunCompleted;
    public required AgentRunOutcome Outcome { get; init; }
    public string? FailureCategory { get; init; }
    public IReadOnlyList<string> UnresolvedCitations { get; init; } = [];
}

public static class AgentEventPayloads
{
    /// <summary>The serialization schema of every payload written by this release.</summary>
    public const short SchemaVersion = 1;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static string Serialize(AgentEventPayload payload) => JsonSerializer.Serialize(payload, Options);
    public static AgentEventPayload Deserialize(string json) =>
        JsonSerializer.Deserialize<AgentEventPayload>(json, Options) ?? throw new JsonException("A journal event requires a payload.");

    /// <summary>The payload's type information under the serializer's options; the contract snapshot describes the stored JSON with it.</summary>
    public static JsonTypeInfo TypeInfo => Options.GetTypeInfo(typeof(AgentEventPayload));
}
