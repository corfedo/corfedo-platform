using System.Text.Json;

namespace Corfedo.Channel.Api;

// Results of client tool calls of one run of the conversation, resolved from the call IDs; the calls must belong to one run started on
// this client connection. Without after, the continuation starts with a run.snapshot.
public sealed record SubmitAiToolResults
{
    public string? After { get; init; }
    public required IReadOnlyList<AiToolResult> Results { get; init; }
    public bool? Stream { get; init; }
}

// Exactly one of output and error: the JSON value the model receives as the call's result, or as its error. At most 64 KiB of UTF-8.
public sealed record AiToolResult
{
    public required Guid CallId { get; init; }
    public JsonElement? Output { get; init; }
    public JsonElement? Error { get; init; }
}

public enum AiToolResultOutcome { Accepted, AlreadyResolved, Conflict, Expired, Cancelled, NotFound, Invalid }

public sealed record AiToolResultStatus
{
    public required Guid CallId { get; init; }
    public required AiToolResultOutcome Outcome { get; init; }
}
