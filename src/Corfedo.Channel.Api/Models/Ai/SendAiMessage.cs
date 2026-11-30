using System.Text.Json;

namespace Corfedo.Channel.Api;

// One user message. The client message ID is the idempotency key: a repeat of the same request returns its run, a different request with
// the same ID is client_message_conflict. Without a conversation the message starts one. The profile an administrator set for API access
// (Settings › Client access) answers.
public sealed record SendAiMessage
{
    public Guid? ConversationId { get; init; }
    public required Guid ClientMessageId { get; init; }
    public required string Text { get; init; }
    public AiSources? Sources { get; init; }
    public IReadOnlyList<AiReference>? References { get; init; }
    public AiRunLimits? Limits { get; init; }
    // Narrows the profile's core tools; absent keeps them all.
    public IReadOnlyList<string>? Tools { get; init; }
    public IReadOnlyList<AiClientTool>? ClientTools { get; init; }
    // A JSON Schema 2020-12 object; the answer is then a JSON value that conforms to it.
    public JsonElement? OutputSchema { get; init; }
    public bool? Stream { get; init; }
}

public enum AiSourceMode { All, Only }

// All authorized repositories, or only the selected repositories and the repositories of the selected saved contexts. Repositories are
// selected by ID, name or glob, as in search scope; each selector must match a repository the caller can read. A name is a canonical
// name such as github.com/owner/name, or its trailing segments such as owner/name or name that exactly one repository has; a URL is
// accepted too.
public sealed record AiSources
{
    public required AiSourceMode Mode { get; init; }
    public IReadOnlyList<RepositorySelector>? Repositories { get; init; }
    public IReadOnlyList<AiSavedContext>? Contexts { get; init; }
}

// A saved context, a named set of repositories the caller keeps, by exactly one of its ID or its name.
public sealed record AiSavedContext
{
    public Guid? ContextId { get; init; }
    public string? Name { get; init; }
}

public enum AiReferenceKind { Repository, File, Directory }

// Something the message is about: a repository, a file at a revision with an optional line range, or a directory at a revision. It tells
// the agent where to look and grants nothing. The repository is given by exactly one of its name, as in sources, or its ID. The label
// defaults to the path, or the repository's canonical name.
public sealed record AiReference
{
    public required AiReferenceKind Kind { get; init; }
    public string? Repository { get; init; }
    public string? RepositoryId { get; init; }
    public string? Revision { get; init; }
    public string? Path { get; init; }
    public AiLineRange? Lines { get; init; }
    public string? Label { get; init; }
}

// One-based inclusive lines.
public sealed record AiLineRange
{
    public required int Start { get; init; }
    public required int End { get; init; }
}

// Lowers the profile's budgets for this run; a value above the profile's is rejected.
public sealed record AiRunLimits
{
    public int? ModelCallBudget { get; init; }
    public int? DeadlineSeconds { get; init; }
    public decimal? CostCap { get; init; }
    public int? MaximumSubagentDepth { get; init; }
    public int? MaximumSubagentFanOut { get; init; }
    public int? ToolCallsPerResponse { get; init; }
    public int? OutputTokensPerCall { get; init; }
    public int? ScriptCallsPerRun { get; init; }
}

// A tool the caller runs. Parameters is the JSON Schema of the call's arguments; results are not validated against a schema.
public sealed record AiClientTool
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required JsonElement Parameters { get; init; }
}
