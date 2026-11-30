using System.Text.Json;

namespace Corfedo.Channel.Api;

public sealed record AiConversationSummary
{
    public required Guid ConversationId { get; init; }
    public required string Title { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastActivityAt { get; init; }
    public required bool Running { get; init; }
}

public sealed record AiConversationPage
{
    public required IReadOnlyList<AiConversationSummary> Conversations { get; init; }
    public string? NextCursor { get; init; }
}

// A page of a conversation's messages, oldest first; earlierBeforeOrdinal requests the page before it.
public sealed record AiConversation
{
    public required Guid ConversationId { get; init; }
    public required string Title { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastActivityAt { get; init; }
    public required bool Running { get; init; }
    public required IReadOnlyList<AiConversationMessage> Messages { get; init; }
    public int? EarlierBeforeOrdinal { get; init; }
}

public sealed record AiConversationMessage
{
    public required Guid MessageId { get; init; }
    public required Guid ClientMessageId { get; init; }
    public required int Ordinal { get; init; }
    public required string Text { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required Guid ProfileId { get; init; }
    public required IReadOnlyList<AiConversationRun> Runs { get; init; }
}

// A run of a message: an ended run carries its outcome, answer, citations and usage; a running one continues on its events.
public sealed record AiConversationRun
{
    public required Guid RunId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public required AiRunStatus Status { get; init; }
    public AiRunOutcome? Outcome { get; init; }
    public string? FailureCategory { get; init; }
    public JsonElement? Answer { get; init; }
    public IReadOnlyDictionary<string, AiCitation>? Citations { get; init; }
    public AiUsage? Usage { get; init; }
    public required string Sequence { get; init; }
}
