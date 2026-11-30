using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Corfedo.Contracts.Ai;

namespace Corfedo.Channel.Mcp.Ai;

// The arguments of ask, ask_output and ask_cancel. Their JSON Schemas are generated from these records and calls are read back into them by the shared
// argument binder (ToolJson).

internal sealed record AskArguments
{
    [Description("The question or task for Corfedo AI, with what you already know that narrows it down."),
     StringLength(StartAgentRunRequest.MaximumTextLength, MinimumLength = 1)]
    public required string Question { get; init; }
    [Description("The conversation of an earlier ask, to ask a follow-up in it; a new conversation when omitted.")]
    public Guid? ConversationId { get; init; }
    [Description("Repository names Corfedo AI may read, as owner/name or name; a name with * or ? is a glob over the whole owner/name, such as acme/* or *-sdk. All repositories you can read when omitted."),
     MaxLength(AskArguments.MaximumRepositories)]
    public string[]? Repositories { get; init; }

    public const int MaximumRepositories = 100;
}

internal sealed record AskOutputArguments
{
    [Description("The conversation_id that ask returned.")]
    public required Guid ConversationId { get; init; }
    [Description("Whether to wait for the answer; true when omitted. false reports the current state at once.")]
    public bool? Block { get; init; }
    [Description("The longest wait in seconds; until the answer when omitted. Keep it below your MCP client's tool call timeout."),
     Range(1, AskOutputArguments.MaximumTimeoutSeconds)]
    public int? Timeout { get; init; }

    public const int MaximumTimeoutSeconds = 8 * 60 * 60;
}

internal sealed record AskCancelArguments
{
    [Description("The conversation_id that ask returned.")]
    public required Guid ConversationId { get; init; }
}
