using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Ai;

/// <summary>The detail levels of a run's trace; Content, System prompt and Costs require Structure.</summary>
[Flags]
public enum AiTraceLevels { None = 0, Structure = 1, Content = 2, SystemPrompt = 4, Costs = 8 }

/// <summary>Own: the caller's runs in conversations they own. All: every run of the tenant, for holders of AgentTracesRead.</summary>
public enum AiTraceScope { Own = 0, All = 1 }

public enum AiRunOrigin { Browser = 1, Api = 2, Mcp = 3, Ai = 4, Integration = 6 }

// Running: no outcome yet. Limited: completed within a budget, deadline, length or spending limit, or stopped by one. Failed: no usable answer.
public enum AiTraceRunFilter { Running = 0, Completed = 1, Limited = 2, Failed = 3, Cancelled = 4 }

public enum AiTraceStatus { Queued = 0, Running = 1, Waiting = 2, Completed = 3, Failed = 4, Cancelled = 5, Interrupted = 6, TimedOut = 7 }

/// <summary>How an attempt ended: its agent finished, it paused to wait for subagent or client tool results, or it failed, was cancelled or was interrupted.</summary>
public enum AiAttemptOutcome { Completed = 0, Awaiting = 1, Failed = 2, Cancelled = 3, Interrupted = 4 }

/// <summary>
/// The caller's agent trace levels on each access path, and the tenant's Agent traces setting with the installation ceiling when the caller
/// may change it.
/// </summary>
[Operation("ai.traces.levels.get", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record GetAgentTraceLevelsRequest : IOperation<GetAgentTraceLevelsResponse>;

[MessagePackObject]
public sealed record GetAgentTraceLevelsResponse
{
    // The caller's levels on each access path, before a run's repository rule.
    [Key(0)] public required AgentTraceAccessLevels Access { get; init; }
    // Present when the caller may change the setting.
    [Key(1)] public TenantAgentTraces? Setting { get; init; }
    /// <summary>The revision of the tenant's AI settings.</summary>
    [Key(2)] public required long Revision { get; init; }
}

[MessagePackObject]
public sealed record AgentTraceAccessLevels
{
    [Key(0)] public required AiTraceLevels OwnRuns { get; init; }
    [Key(1)] public required AiTraceLevels EveryRun { get; init; }
}

/// <summary>The Agent traces setting: the levels of each audience, and the highest Every run levels the installation allows.</summary>
[MessagePackObject]
public sealed record TenantAgentTraces
{
    [Key(0)] public required AiTraceLevels OwnRuns { get; init; }
    [Key(1)] public required AiTraceLevels EveryRun { get; init; }
    [Key(2)] public required AiTraceLevels EveryRunCeiling { get; init; }
}

/// <summary>
/// Changes the Agent traces setting. Each row is None or Structure with any of Content, System prompt (Own runs only) and Costs; an Every run
/// level outside the installation ceiling is rejected.
/// </summary>
[Operation("ai.traces.levels.set", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SettingsWrite)]
[MessagePackObject]
public sealed record SetAgentTraceLevelsRequest : IOperation<SetAgentTraceLevelsResponse>
{
    private const AiTraceLevels Known = AiTraceLevels.Structure | AiTraceLevels.Content | AiTraceLevels.SystemPrompt | AiTraceLevels.Costs;

    [Key(0)] public required AiTraceLevels OwnRuns { get; init; }
    [Key(1)] public required AiTraceLevels EveryRun { get; init; }
    [Key(2)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        if (!Row(OwnRuns) || !Row(EveryRun) || (EveryRun & AiTraceLevels.SystemPrompt) != 0)
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Each row of Agent traces is None or Structure with other levels. System prompt of every run follows AI management and has no setting.");
        if (ExpectedRevision < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A non-negative expected revision is required.");
    }

    private static bool Row(AiTraceLevels levels) => (levels & ~Known) == 0 && (levels == AiTraceLevels.None || (levels & AiTraceLevels.Structure) != 0);
}

[MessagePackObject]
public sealed record SetAgentTraceLevelsResponse
{
    [Key(0)] public required TenantAgentTraces Setting { get; init; }
    [Key(1)] public required long Revision { get; init; }
}

/// <summary>
/// Runs newest first, with ties broken by descending ID, in active conversations: the caller's own or, with All, every run of the tenant. A
/// title query needs Content in the scope; rows whose Content the caller may not see never match it, so a page can hold fewer rows than
/// the limit while a next cursor remains.
/// </summary>
[Operation("ai.traces.runs.list", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record ListAgentRunsRequest : IOperation<ListAgentRunsResponse>
{
    public const int MaximumQueryLength = 200, MaximumCursorLength = 200, MaximumLimit = 100;

    [Key(0)] public AiTraceScope Scope { get; init; }
    [Key(1)] public Guid? ActorId { get; init; }
    [Key(2)] public AiRunOrigin? Origin { get; init; }
    [Key(3)] public AiTraceRunFilter? Outcome { get; init; }
    [Key(4)] public Guid? ProfileId { get; init; }
    [Key(5)] public DateTimeOffset? From { get; init; }
    [Key(6)] public DateTimeOffset? To { get; init; }
    [Key(7)] public string? Query { get; init; }
    [Key(8)] public string? Cursor { get; init; }
    [Key(9)] public int Limit { get; init; } = 50;

    public void Validate()
    {
        if (!Enum.IsDefined(Scope) || ActorId == Guid.Empty || ProfileId == Guid.Empty || (Origin is { } origin && !Enum.IsDefined(origin))
            || (Outcome is { } outcome && !Enum.IsDefined(outcome)) || From > To
            || Query is { Length: 0 or > MaximumQueryLength } || Query?.Any(char.IsControl) == true || Cursor is { Length: 0 or > MaximumCursorLength }
            || Limit is < 1 or > MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A run list has a known scope and filters, a range that does not end before it starts, a query of 1–{MaximumQueryLength} characters without control characters, a cursor from a previous page and 1–{MaximumLimit} runs.");
    }
}

[MessagePackObject]
public sealed record ListAgentRunsResponse
{
    [Key(0)] public required IReadOnlyList<AiTraceRunSummary> Runs { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    /// <summary>The caller's levels in each scope; a scope without Structure is not available.</summary>
    [Key(2)] public required AiTraceLevels OwnRuns { get; init; }
    [Key(3)] public required AiTraceLevels EveryRun { get; init; }
    /// <summary>The origins the scope has runs for.</summary>
    [Key(4)] public required IReadOnlyList<AiRunOrigin> Origins { get; init; }
}

/// <summary>
/// One run of a list: its turn, the question and title with Content in a conversation the caller owns, and the total cost with Costs; the
/// levels are the caller's on this run.
/// </summary>
[MessagePackObject]
public sealed record AiTraceRunSummary
{
    [Key(0)] public required Guid RunId { get; init; }
    [Key(1)] public required Guid ConversationId { get; init; }
    [Key(2)] public string? ConversationTitle { get; init; }
    [Key(3)] public required Guid ActorId { get; init; }
    /// <summary>The actor's name in the tenant directory; null when unnamed.</summary>
    [Key(4)] public string? ActorName { get; init; }
    [Key(5)] public required AiRunOrigin Origin { get; init; }
    [Key(6)] public string? ClientName { get; init; }
    [Key(7)] public string? ClientVersion { get; init; }
    [Key(8)] public required Guid ProfileId { get; init; }
    /// <summary>The profile's name; null once the profile is deleted.</summary>
    [Key(9)] public string? ProfileName { get; init; }
    [Key(10)] public required string Model { get; init; }
    [Key(11)] public required AiTraceStatus Status { get; init; }
    [Key(12)] public AiRunOutcome? Outcome { get; init; }
    [Key(13)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(14)] public DateTimeOffset? CompletedAt { get; init; }
    [Key(15)] public required int ModelCalls { get; init; }
    [Key(16)] public required int ToolCalls { get; init; }
    [Key(17)] public decimal? Cost { get; init; }
    [Key(18)] public required AiTraceLevels Levels { get; init; }
    /// <summary>The position of the run's message among the conversation's messages, from 1; runs answering one message share it.</summary>
    [Key(19)] public required int Turn { get; init; }
    /// <summary>The run's message text.</summary>
    [Key(20)] public string? Question { get; init; }
}

/// <summary>
/// A run's whole trace at Structure, with Costs fields when allowed, in one response; nodes are in display order, each after its parent.
/// The scope names the access path: Own finds only the caller's runs in conversations they own; All needs every run's Structure. Runs of
/// deleted conversations, runs outside the scope and runs the caller has no level on are not found.
/// </summary>
[Operation("ai.traces.runs.get", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record GetAgentRunTraceRequest : IOperation<GetAgentRunTraceResponse>
{
    [Key(0)] public required Guid RunId { get; init; }
    [Key(1)] public AiTraceScope Scope { get; init; }

    public void Validate()
    {
        if (RunId == Guid.Empty || !Enum.IsDefined(Scope))
            throw new OperationFailure(FailureCode.InvalidArgument, "A run ID and a known scope are required.");
    }
}

[MessagePackObject]
public sealed record GetAgentRunTraceResponse
{
    [Key(0)] public required AiTraceRun Run { get; init; }
    [Key(1)] public required IReadOnlyList<AiTraceNode> Nodes { get; init; }
    [Key(2)] public required AiTraceLevels Levels { get; init; }
    /// <summary>Content applies on this run's access path but needs read access to every repository the run could read.</summary>
    [Key(3)] public required bool ContentNeedsRepositories { get; init; }
    /// <summary>The server time the trace was read at; nodes without an end are in progress until then.</summary>
    [Key(4)] public required DateTimeOffset ReadAt { get; init; }
}

[MessagePackObject]
public sealed record AiTraceRun
{
    [Key(0)] public required Guid RunId { get; init; }
    [Key(1)] public required Guid ConversationId { get; init; }
    [Key(2)] public string? ConversationTitle { get; init; }
    /// <summary>Whether the caller owns the run's conversation.</summary>
    [Key(3)] public required bool ConversationOwned { get; init; }
    [Key(4)] public required Guid ActorId { get; init; }
    [Key(5)] public string? ActorName { get; init; }
    [Key(6)] public required AiRunOrigin Origin { get; init; }
    [Key(7)] public string? ClientName { get; init; }
    [Key(8)] public string? ClientVersion { get; init; }
    [Key(9)] public required Guid ProfileId { get; init; }
    [Key(10)] public required int ProfileVersion { get; init; }
    [Key(11)] public string? ProfileName { get; init; }
    [Key(12)] public required string Model { get; init; }
    [Key(13)] public string? SubagentModel { get; init; }
    [Key(14)] public required AiTraceStatus Status { get; init; }
    [Key(15)] public AiRunOutcome? Outcome { get; init; }
    [Key(16)] public string? FailureCategory { get; init; }
    [Key(17)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(18)] public DateTimeOffset? CompletedAt { get; init; }
    [Key(19)] public required int ModelCallBudget { get; init; }
    [Key(20)] public required int ModelCallsAdmitted { get; init; }
    /// <summary>With Costs: the run's cost cap, its committed cost and the estimates reserved by calls in progress.</summary>
    [Key(21)] public decimal? CostCap { get; init; }
    [Key(22)] public decimal? CostCommitted { get; init; }
    [Key(23)] public decimal? CostReserved { get; init; }
    /// <summary>The position of the run's message among the conversation's messages, from 1.</summary>
    [Key(24)] public required int Turn { get; init; }
    /// <summary>With Content: the run's message text.</summary>
    [Key(25)] public string? Question { get; init; }
    /// <summary>When cancellation was requested, and by whom with their name in the tenant directory; no actor when the platform requested it.</summary>
    [Key(26)] public DateTimeOffset? CancellationRequestedAt { get; init; }
    [Key(27)] public Guid? CancellationRequestedBy { get; init; }
    [Key(28)] public string? CancellationRequestedByName { get; init; }
}

/// <summary>
/// Ends any unfinished run the caller sees with the Every run scope at once, whatever its channel, as cancelled: running instances end
/// without waiting for their executors, whose later writes are rejected, admitted model calls are charged at their estimates, and open
/// waits are cancelled. Other runs, including those of deleted conversations, are not found. The outcome is Cancelled, or AlreadyEnded for
/// a run that had ended.
/// </summary>
[Operation("ai.traces.runs.cancel", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record CancelWorkspaceAgentRunRequest : IOperation<CancelWorkspaceAgentRunResponse>
{
    [Key(0)] public required Guid RunId { get; init; }

    public void Validate()
    {
        if (RunId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A run ID is required.");
    }
}

[MessagePackObject]
public sealed record CancelWorkspaceAgentRunResponse
{
    [Key(0)] public required CancelAgentRunOutcome Outcome { get; init; }
}

public enum AiTraceNodeKind { Run = 0, Agent = 1, Attempt = 2, ModelCall = 3, Tool = 4, Wait = 5 }
public enum AiModelCallKind { Normal = 0, Final = 1, Repair = 2 }
public enum AiCostSource { Reported = 0, Priced = 1 }

/// <summary>
/// One node of a trace. Its span runs from <see cref="StartedAt"/> to <see cref="EndedAt"/>, which is null while it is in progress. A
/// model call is a step when it settled; an admitted call is the attempt's call in progress and has no usage; an interrupted call has usage
/// only when the provider reported it. <see cref="Cost"/> is the node's own charge, or for a call in progress its estimate; <see cref="TotalCost"/>
/// is the charge of its subtree's settled and interrupted calls, on runs, agents, attempts and delegate calls. Token totals sum the
/// reported counts of the subtree's calls.
/// </summary>
[MessagePackObject]
public sealed record AiTraceNode
{
    [Key(0)] public required string NodeId { get; init; }
    [Key(1)] public string? ParentId { get; init; }
    [Key(2)] public required AiTraceNodeKind Kind { get; init; }
    [Key(3)] public required AiTraceStatus Status { get; init; }
    [Key(4)] public required DateTimeOffset StartedAt { get; init; }
    [Key(5)] public DateTimeOffset? EndedAt { get; init; }
    /// <summary>The agent's or call's model, or the tool's name.</summary>
    [Key(6)] public string? Name { get; init; }
    /// <summary>With Content: the start of a tool call's arguments, or of a subagent's delegate call arguments, for the row's short form.</summary>
    [Key(7)] public string? Arguments { get; init; }
    [Key(8)] public string? FailureCategory { get; init; }
    [Key(9)] public string? ErrorCode { get; init; }
    [Key(10)] public int? Depth { get; init; }
    [Key(11)] public int? AttemptNumber { get; init; }
    [Key(12)] public int? StepNumber { get; init; }
    [Key(13)] public AiModelCallKind? CallKind { get; init; }
    [Key(14)] public AiRunToolKind? ToolKind { get; init; }
    [Key(15)] public AiWaitKind? WaitKind { get; init; }
    [Key(16)] public int? ResultCount { get; init; }
    [Key(17)] public int? EvidenceCount { get; init; }
    [Key(18)] public long? InputTokens { get; init; }
    [Key(19)] public long? OutputTokens { get; init; }
    [Key(20)] public long? CacheReadTokens { get; init; }
    [Key(21)] public long? CacheWriteTokens { get; init; }
    [Key(22)] public long? ReasoningTokens { get; init; }
    [Key(23)] public decimal? Cost { get; init; }
    [Key(24)] public AiCostSource? CostSource { get; init; }
    [Key(25)] public decimal? CostEstimate { get; init; }
    [Key(26)] public decimal? TotalCost { get; init; }
    /// <summary>How an ended attempt ended.</summary>
    [Key(27)] public AiAttemptOutcome? AttemptOutcome { get; init; }
}

/// <summary>
/// One node's Content and, for the run node, the System prompt and the composition, each when the caller's levels allow it. Text is
/// returned as stored; reasoning continuations are never returned. Reading Content or the System prompt of another actor's run through
/// the Every run path is audited. The scope finds the run as it does for the trace.
/// </summary>
[Operation("ai.traces.nodes.get", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record GetAgentTraceNodeRequest : IOperation<GetAgentTraceNodeResponse>
{
    public const int MaximumNodeIdLength = 100;

    [Key(0)] public required Guid RunId { get; init; }
    [Key(1)] public required string NodeId { get; init; }
    [Key(2)] public AiTraceScope Scope { get; init; }

    public void Validate()
    {
        if (RunId == Guid.Empty || NodeId is not { Length: > 0 and <= MaximumNodeIdLength } || !Enum.IsDefined(Scope))
            throw new OperationFailure(FailureCode.InvalidArgument, "A run ID, a node ID from its trace and a known scope are required.");
    }
}

[MessagePackObject]
public sealed record GetAgentTraceNodeResponse
{
    [Key(0)] public required AiTraceLevels Levels { get; init; }
    [Key(1)] public required bool ContentNeedsRepositories { get; init; }
    /// <summary>With Content: the node's transcript entries in order, without reasoning.</summary>
    [Key(2)] public IReadOnlyList<AiTraceEntry>? Entries { get; init; }
    /// <summary>With Content: the evidence a tool call returned, with that call's occurrences.</summary>
    [Key(3)] public IReadOnlyList<AiRunEvidence>? Evidence { get; init; }
    /// <summary>With Content, for a client tool wait: the result the caller supplied.</summary>
    [Key(4)] public string? WaitResult { get; init; }
    [Key(5)] public AiTraceRunInputs? Inputs { get; init; }
    /// <summary>For an agent and for a delegate call with its subagent: that agent's composition.</summary>
    [Key(6)] public AiTraceAgentComposition? Agent { get; init; }
}

/// <summary>The composition an agent runs with: <see cref="Main"/> for the root and its forks, the subagent ones for fresh subagents.</summary>
public enum AiAgentComposition { Main = 0, Subagent = 1, LastLevelSubagent = 2 }

/// <summary>
/// An agent's composition and its system prompt's included and omitted sections at Structure, and with System prompt the system prompt,
/// its output schema replaced by <see cref="AiTraceRunInputs.OutputSchemaMarker"/>.
/// </summary>
[MessagePackObject]
public sealed record AiTraceAgentComposition
{
    [Key(0)] public required AiAgentComposition Composition { get; init; }
    [Key(1)] public required IReadOnlyList<string> IncludedSections { get; init; }
    [Key(2)] public required IReadOnlyList<AiOmittedSection> OmittedSections { get; init; }
    [Key(3)] public string? SystemPrompt { get; init; }
}

public enum AiTraceEntryKind { UserInput = 0, AssistantText = 1, ToolCall = 2, ToolResult = 3, RuntimeNote = 4, SegmentStarted = 5 }

[MessagePackObject]
public sealed record AiTraceEntry
{
    [Key(0)] public required AiTraceEntryKind Kind { get; init; }
    [Key(1)] public required int StepNumber { get; init; }
    [Key(2)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(3)] public string? Text { get; init; }
    [Key(4)] public Guid? ToolInvocationId { get; init; }
    [Key(5)] public string? ToolName { get; init; }
    [Key(6)] public bool? IsError { get; init; }
}

/// <summary>
/// The run node's composition: the included and omitted prompt sections at Structure; the message, the caller's output schema and client
/// tool declarations with Content; the system prompt with System prompt, its output schema replaced by a marker.
/// </summary>
[MessagePackObject]
public sealed record AiTraceRunInputs
{
    public const string OutputSchemaMarker = "[output schema]";

    [Key(0)] public required IReadOnlyList<string> IncludedSections { get; init; }
    [Key(1)] public required IReadOnlyList<AiOmittedSection> OmittedSections { get; init; }
    [Key(2)] public string? Message { get; init; }
    [Key(3)] public string? OutputSchema { get; init; }
    [Key(4)] public IReadOnlyList<AiTraceClientTool>? ClientTools { get; init; }
    [Key(5)] public string? SystemPrompt { get; init; }
}

[MessagePackObject]
public sealed record AiOmittedSection
{
    [Key(0)] public required string Id { get; init; }
    [Key(1)] public required string Reason { get; init; }
}

[MessagePackObject]
public sealed record AiTraceClientTool
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required string Description { get; init; }
    [Key(2)] public required string ParametersSchema { get; init; }
}
