namespace Corfedo.Data.Entities.Ai;

/// <summary>
/// One append-only transcript entry of an agent instance. Each provider request is a projection of the transcript; entries are never
/// edited.
/// </summary>
public abstract class AgentTranscriptEntry
{
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public Guid AgentInstanceId { get; set; }
    public int Ordinal { get; set; }
    public int StepNumber { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class TranscriptUserInput : AgentTranscriptEntry
{
    public string Text { get; set; } = "";
}

public sealed class TranscriptAssistantText : AgentTranscriptEntry
{
    public string Text { get; set; } = "";
}

public sealed class TranscriptToolCall : AgentTranscriptEntry
{
    public Guid ToolInvocationId { get; set; }
    public string ToolName { get; set; } = "";
    public string Arguments { get; set; } = "";
}

/// <summary>The exact content sent to the model for one tool call.</summary>
public sealed class TranscriptToolResult : AgentTranscriptEntry
{
    public Guid ToolInvocationId { get; set; }
    public string Content { get; set; } = "";
    public bool IsError { get; set; }
}

/// <summary>An opaque reasoning continuation, sent back only to the provider endpoint and model that produced it.</summary>
public sealed class TranscriptReasoning : AgentTranscriptEntry
{
    public AiProviderKind Provider { get; set; }
    public string Endpoint { get; set; } = "";
    public string Model { get; set; } = "";
    public string Continuation { get; set; } = "";
}

/// <summary>Context the runtime adds for the model, such as <c>run_context</c> before the user message; replayed unchanged.</summary>
public sealed class TranscriptRuntimeNote : AgentTranscriptEntry
{
    public string Text { get; set; } = "";
}

/// <summary>Marks the start of a new context segment; earlier entries stay.</summary>
public sealed class TranscriptSegmentStarted : AgentTranscriptEntry;
