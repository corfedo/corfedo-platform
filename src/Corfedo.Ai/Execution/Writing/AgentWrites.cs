using Corfedo.Ai.Conversations;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Execution.Writing;

public enum AgentWriteResult { Committed = 0, Lost = 1, RunStopped = 2 }

/// <summary>One durable change of an executing instance, applied in the writer's order.</summary>
public abstract record AgentWrite;

/// <summary>Streamed text of the root agent's current step; journal only, the transcript receives the step's text when it completes.</summary>
public sealed record AgentTextWrite : AgentWrite
{
    public required int StepNumber { get; init; }
    public required string Text { get; init; }
}

/// <summary>
/// A completed model call: its content in response order (text, reasoning continuations and tool calls), and the settlement of its admitted
/// call with the usage and any cost the provider reported.
/// </summary>
public sealed record AgentStepWrite : AgentWrite
{
    public required Guid CallId { get; init; }
    public required int StepNumber { get; init; }
    public IReadOnlyList<AgentStepContent> Content { get; init; } = [];
    public required AgentStepFinish Finish { get; init; }
    public AgentUsage Usage { get; init; } = new();
    public decimal? ReportedCost { get; init; }
    // Set on the last step of an instance, which has no tool calls: the instance ends in the step's transaction, with the run for the root
    // agent and with the parent's wait for a subagent. A root answer that still does not conform to the output schema after its repair ends
    // the run as structured_output_invalid.
    public AgentRunOutcome? Outcome { get; init; }

    public IReadOnlyList<AgentToolCallWrite> ToolCalls => [.. Content.OfType<AgentToolCallWrite>()];
}

/// <summary>
/// The start of a new context segment after the step <see cref="StepNumber"/>: a segment marker and the segment's opening user message.
/// </summary>
public sealed record AgentSegmentWrite : AgentWrite
{
    public required int StepNumber { get; init; }
    public required string Text { get; init; }
}

/// <summary>One content block of a step.</summary>
public abstract record AgentStepContent;

public sealed record AgentStepText : AgentStepContent
{
    public required string Text { get; init; }
}

/// <summary>A reasoning continuation with the provider endpoint and model that produced it.</summary>
public sealed record AgentStepReasoning : AgentStepContent
{
    public required AiProviderKind Provider { get; init; }
    public required string Endpoint { get; init; }
    public required string Model { get; init; }
    public required string Continuation { get; init; }
}

public sealed record AgentToolCallWrite : AgentStepContent
{
    public required Guid ToolInvocationId { get; init; }
    public required string Name { get; init; }
    public required string Arguments { get; init; }
    public required ToolInvocationKind Kind { get; init; }
}

/// <summary>Token counts a provider reported; null when unknown.</summary>
public sealed record AgentUsage
{
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? CacheReadTokens { get; init; }
    public long? CacheWriteTokens { get; init; }
    public long? ReasoningTokens { get; init; }
}

/// <summary>The exact content sent to the model for one tool call, with the evidence of its returned items.</summary>
public sealed record AgentToolResultWrite : AgentWrite
{
    public required Guid ToolInvocationId { get; init; }
    public required string Content { get; init; }
    public string? ErrorCode { get; init; }
    public int? ResultCount { get; init; }
    public required long DurationMilliseconds { get; init; }
    public IReadOnlyList<AgentEvidenceWrite> Evidence { get; init; } = [];
}

/// <summary>
/// The return of one evidence item by a tool call under its conversation-scoped ordinal, with the thing, its repository's canonical name (none
/// for an advisory), its first rank in the result and the lines the result showed; its citation key is <c>c</c> followed by the ordinal.
/// </summary>
public sealed record AgentEvidenceWrite
{
    public required int Ordinal { get; init; }
    public required EvidenceIdentity Identity { get; init; }
    public string? RepositoryName { get; init; }
    public required int Rank { get; init; }
    public IReadOnlyList<EvidenceLines> Lines { get; init; } = [];

    public string CitationKey => Key(Ordinal);
    public static string Key(int ordinal) => "c" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
