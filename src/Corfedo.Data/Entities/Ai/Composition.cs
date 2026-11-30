namespace Corfedo.Data.Entities.Ai;

public enum AiOutputChannel { Web = 0, Api = 1, Slack = 2, Teams = 3 }

/// <summary>
/// The system prompt and tool list an agent instance runs with: <see cref="Main"/> for the root and its forks, <see cref="Subagent"/> for a
/// fresh subagent below the maximum depth and <see cref="LastLevelSubagent"/> for one at the maximum depth. A fork keeps its parent's.
/// </summary>
public enum AgentComposition { Main = 0, Subagent = 1, LastLevelSubagent = 2 }

/// <summary>The frozen composition of a run, recorded at start; replays use it unchanged.</summary>
public sealed class AgentRunComposition
{
    public Guid RunId { get; set; }
    public Guid TenantId { get; set; }
    public AiOutputChannel OutputChannel { get; set; }
    // The JSON Schema 2020-12 the root agent's final answer conforms to; null when the answer is Markdown.
    public string? OutputSchema { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>An included prompt section with the SHA-256 of its template and of its rendered content, as lowercase hexadecimal.</summary>
public sealed class ComposedSection
{
    public string Id { get; set; } = "";
    public string TemplateHash { get; set; } = "";
    public string ContentHash { get; set; } = "";
}

public sealed class OmittedSection
{
    public string Id { get; set; } = "";
    public string Reason { get; set; } = "";
}

/// <summary>A system prompt with its included and omitted sections, stored once per tenant by the SHA-256 of all three.</summary>
public sealed class AiPromptDefinition
{
    public Guid TenantId { get; set; }
    public byte[] Hash { get; set; } = [];
    public string Text { get; set; } = "";
    public List<ComposedSection> Sections { get; set; } = [];
    public List<OmittedSection> Omissions { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The system prompt of one of a run's compositions; a run has one for each composition its depth reaches.</summary>
public sealed class AgentRunPrompt
{
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public AgentComposition Composition { get; set; }
    public byte[] PromptHash { get; set; } = [];
}

public enum AiToolKind { Core = 0, Client = 1 }

/// <summary>A tool definition stored once per tenant by the SHA-256 of its canonical content.</summary>
public sealed class AiToolDefinition
{
    public Guid TenantId { get; set; }
    public byte[] Hash { get; set; } = [];
    public AiToolKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string ParametersSchema { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The tool at one position of the frozen tool list of one of a run's compositions.</summary>
public sealed class AgentRunTool
{
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public AgentComposition Composition { get; set; }
    public int Ordinal { get; set; }
    public byte[] ToolDefinitionHash { get; set; } = [];
}
