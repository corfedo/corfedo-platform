using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of run lists, traces and trace nodes. Amounts are US dollars; fields of levels the viewer lacks are absent. Enums bound from
// the query string are written by name.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserTraceLevel>))]
public enum BrowserTraceLevel
{
    [JsonStringEnumMemberName("structure")] Structure,
    [JsonStringEnumMemberName("content")] Content,
    [JsonStringEnumMemberName("system_prompt")] SystemPrompt,
    [JsonStringEnumMemberName("costs")] Costs
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserTraceScope>))]
public enum BrowserTraceScope { Mine, All }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserRunOrigin>))]
public enum BrowserRunOrigin { Browser, Api, Mcp, Ai, Integration }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserRunFilter>))]
public enum BrowserRunFilter { Running, Completed, Limited, Failed, Cancelled }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserTraceStatus>))]
public enum BrowserTraceStatus
{
    [JsonStringEnumMemberName("queued")] Queued,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("waiting")] Waiting,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
    [JsonStringEnumMemberName("interrupted")] Interrupted,
    [JsonStringEnumMemberName("timed_out")] TimedOut
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAttemptOutcome>))]
public enum BrowserAttemptOutcome
{
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("awaiting")] Awaiting,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
    [JsonStringEnumMemberName("interrupted")] Interrupted
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserTraceNodeKind>))]
public enum BrowserTraceNodeKind
{
    [JsonStringEnumMemberName("run")] Run,
    [JsonStringEnumMemberName("agent")] Agent,
    [JsonStringEnumMemberName("attempt")] Attempt,
    [JsonStringEnumMemberName("model_call")] ModelCall,
    [JsonStringEnumMemberName("tool")] Tool,
    [JsonStringEnumMemberName("wait")] Wait
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserModelCallKind>))]
public enum BrowserModelCallKind
{
    [JsonStringEnumMemberName("normal")] Normal,
    [JsonStringEnumMemberName("final")] Final,
    [JsonStringEnumMemberName("repair")] Repair
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserCostSource>))]
public enum BrowserCostSource
{
    [JsonStringEnumMemberName("reported")] Reported,
    [JsonStringEnumMemberName("priced")] Priced
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserTraceWaitKind>))]
public enum BrowserTraceWaitKind
{
    [JsonStringEnumMemberName("subagent")] Subagent,
    [JsonStringEnumMemberName("client_tool")] ClientTool
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserTraceEntryKind>))]
public enum BrowserTraceEntryKind
{
    [JsonStringEnumMemberName("user_input")] UserInput,
    [JsonStringEnumMemberName("assistant_text")] AssistantText,
    [JsonStringEnumMemberName("tool_call")] ToolCall,
    [JsonStringEnumMemberName("tool_result")] ToolResult,
    [JsonStringEnumMemberName("runtime_note")] RuntimeNote,
    [JsonStringEnumMemberName("segment_started")] SegmentStarted
}

/// <summary>The viewer's agent trace levels on their own runs and, with the Agent traces permission, on every run.</summary>
public sealed record BrowserTraceAccess
{
    public required IReadOnlyList<BrowserTraceLevel> OwnRuns { get; init; }
    public required IReadOnlyList<BrowserTraceLevel> EveryRun { get; init; }
}

/// <summary>The Agent traces setting and the highest Every run levels this installation allows.</summary>
public sealed record BrowserAgentTracesSetting
{
    public required IReadOnlyList<BrowserTraceLevel> OwnRuns { get; init; }
    public required IReadOnlyList<BrowserTraceLevel> EveryRun { get; init; }
    public required IReadOnlyList<BrowserTraceLevel> EveryRunAvailable { get; init; }
}

public sealed record BrowserAgentTraceLevels
{
    /// <summary>The caller's run trace levels on each access path.</summary>
    public required BrowserTraceAccess Access { get; init; }
    /// <summary>The Agent traces setting; present when the caller may change it.</summary>
    public BrowserAgentTracesSetting? Setting { get; init; }
    /// <summary>The revision of the workspace AI settings, a decimal string.</summary>
    public required string Revision { get; init; }
}

/// <summary>The Agent traces setting after a change, with the new revision of the workspace AI settings.</summary>
public sealed record BrowserAgentTracesChanged
{
    public required BrowserAgentTracesSetting Setting { get; init; }
    public required string Revision { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAgentTracesChange
{
    public required IReadOnlyList<BrowserTraceLevel> OwnRuns { get; init; }
    public required IReadOnlyList<BrowserTraceLevel> EveryRun { get; init; }
    public required string ExpectedRevision { get; init; }
}

public sealed record BrowserRunPage
{
    public required IReadOnlyList<BrowserRunSummary> Runs { get; init; }
    public string? NextCursor { get; init; }
    public required BrowserTraceAccess Access { get; init; }
    /// <summary>The origins this scope has runs for; listed on the first page only.</summary>
    public required IReadOnlyList<BrowserRunOrigin> Origins { get; init; }
}

public sealed record BrowserRunSummary
{
    public required Guid RunId { get; init; }
    public required Guid ConversationId { get; init; }
    public string? ConversationTitle { get; init; }
    public required Guid ActorId { get; init; }
    public string? ActorName { get; init; }
    public required BrowserRunOrigin Origin { get; init; }
    public string? ClientName { get; init; }
    public string? ClientVersion { get; init; }
    public required Guid ProfileId { get; init; }
    public string? ProfileName { get; init; }
    public required string Model { get; init; }
    public required BrowserTraceStatus Status { get; init; }
    public BrowserAgentRunOutcome? Outcome { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public required int ModelCalls { get; init; }
    public required int ToolCalls { get; init; }
    public decimal? Cost { get; init; }
    public required IReadOnlyList<BrowserTraceLevel> Levels { get; init; }
    public required int Turn { get; init; }
    public string? Question { get; init; }
}

public sealed record BrowserRunTrace
{
    public required BrowserTraceRun Run { get; init; }
    public required IReadOnlyList<BrowserTraceNode> Nodes { get; init; }
    public required IReadOnlyList<BrowserTraceLevel> Levels { get; init; }
    public required bool ContentNeedsRepositories { get; init; }
    public required DateTimeOffset ReadAt { get; init; }
}

public sealed record BrowserTraceRun
{
    public required Guid RunId { get; init; }
    public required Guid ConversationId { get; init; }
    public string? ConversationTitle { get; init; }
    public required bool ConversationOwned { get; init; }
    public required Guid ActorId { get; init; }
    public string? ActorName { get; init; }
    public required BrowserRunOrigin Origin { get; init; }
    public string? ClientName { get; init; }
    public string? ClientVersion { get; init; }
    public required Guid ProfileId { get; init; }
    public required int ProfileVersion { get; init; }
    public string? ProfileName { get; init; }
    public required string Model { get; init; }
    public string? SubagentModel { get; init; }
    public required BrowserTraceStatus Status { get; init; }
    public BrowserAgentRunOutcome? Outcome { get; init; }
    public string? FailureCategory { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public required int ModelCallBudget { get; init; }
    public required int ModelCallsAdmitted { get; init; }
    public decimal? CostCap { get; init; }
    public decimal? CostCommitted { get; init; }
    public decimal? CostReserved { get; init; }
    public required int Turn { get; init; }
    public string? Question { get; init; }
    /// <summary>When cancellation was requested and by whom; no actor when the platform requested it.</summary>
    public DateTimeOffset? CancellationRequestedAt { get; init; }
    public Guid? CancellationRequestedBy { get; init; }
    public string? CancellationRequestedByName { get; init; }
}

/// <summary>One trace node in display order, after its parent; the server's node ID is stable across reads.</summary>
public sealed record BrowserTraceNode
{
    public required string NodeId { get; init; }
    public string? ParentId { get; init; }
    public required BrowserTraceNodeKind Kind { get; init; }
    public required BrowserTraceStatus Status { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public string? Name { get; init; }
    public string? Arguments { get; init; }
    public string? FailureCategory { get; init; }
    public string? ErrorCode { get; init; }
    public int? Depth { get; init; }
    public int? AttemptNumber { get; init; }
    public int? StepNumber { get; init; }
    public BrowserModelCallKind? CallKind { get; init; }
    public BrowserRunToolKind? ToolKind { get; init; }
    public BrowserTraceWaitKind? WaitKind { get; init; }
    public int? ResultCount { get; init; }
    public int? EvidenceCount { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? CacheReadTokens { get; init; }
    public long? CacheWriteTokens { get; init; }
    public long? ReasoningTokens { get; init; }
    public decimal? Cost { get; init; }
    public BrowserCostSource? CostSource { get; init; }
    public decimal? CostEstimate { get; init; }
    public decimal? TotalCost { get; init; }
    public BrowserAttemptOutcome? AttemptOutcome { get; init; }
}

public sealed record BrowserTraceNodeDetail
{
    public required IReadOnlyList<BrowserTraceLevel> Levels { get; init; }
    public required bool ContentNeedsRepositories { get; init; }
    public IReadOnlyList<BrowserTraceEntry>? Entries { get; init; }
    public IReadOnlyList<BrowserRunEvidence>? Evidence { get; init; }
    public string? WaitResult { get; init; }
    public BrowserTraceRunInputs? Inputs { get; init; }
    /// <summary>For an agent and for a delegate call with its subagent: that agent's composition.</summary>
    public BrowserTraceAgentComposition? Agent { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAgentComposition>))]
public enum BrowserAgentComposition
{
    [JsonStringEnumMemberName("main")] Main,
    [JsonStringEnumMemberName("subagent")] Subagent,
    [JsonStringEnumMemberName("last_level_subagent")] LastLevelSubagent
}

/// <summary>The composition an agent runs with and its system prompt's sections, and with System prompt the system prompt.</summary>
public sealed record BrowserTraceAgentComposition
{
    public required BrowserAgentComposition Composition { get; init; }
    public required IReadOnlyList<string> IncludedSections { get; init; }
    public required IReadOnlyList<BrowserOmittedSection> OmittedSections { get; init; }
    public string? SystemPrompt { get; init; }
}

public sealed record BrowserTraceEntry
{
    public required BrowserTraceEntryKind Kind { get; init; }
    public required int StepNumber { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public string? Text { get; init; }
    public Guid? ToolInvocationId { get; init; }
    public string? ToolName { get; init; }
    public bool? IsError { get; init; }
}

/// <summary>The run's composition: section IDs, and with the levels allowing it the message, output schema, client tools and system prompt.</summary>
public sealed record BrowserTraceRunInputs
{
    public required IReadOnlyList<string> IncludedSections { get; init; }
    public required IReadOnlyList<BrowserOmittedSection> OmittedSections { get; init; }
    public string? Message { get; init; }
    public string? OutputSchema { get; init; }
    public IReadOnlyList<BrowserTraceClientTool>? ClientTools { get; init; }
    public string? SystemPrompt { get; init; }
}

public sealed record BrowserOmittedSection
{
    public required string Id { get; init; }
    public required string Reason { get; init; }
}

public sealed record BrowserTraceClientTool
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string ParametersSchema { get; init; }
}
