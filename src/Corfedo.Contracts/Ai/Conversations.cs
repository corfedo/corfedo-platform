using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Ai;

/// <summary>
/// Where a conversation started and continues. A Slack conversation continues only in its Slack thread, an API conversation only through the
/// public API, an MCP conversation only over MCP.
/// </summary>
public enum AiConversationSource { Web = 0, Slack = 1, Api = 2, Mcp = 3, Teams = 4 }

public enum AiConversationSourceFilter { Web = 0, Slack = 1, Api = 2, All = 3, Teams = 4 }

/// <summary>A conversation of the caller: its title, last activity, source and whether a run of it is in progress.</summary>
[MessagePackObject]
public sealed record AiConversationSummary
{
    [Key(0)] public required Guid ConversationId { get; init; }
    [Key(1)] public required string Title { get; init; }
    [Key(2)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(3)] public required DateTimeOffset LastActivityAt { get; init; }
    [Key(4)] public required bool Running { get; init; }
    [Key(5)] public required long Revision { get; init; }
    [Key(6)] public required AiConversationSource Source { get; init; }
}

/// <summary>
/// The caller's conversations of one source (Web unless asked), most recently active first; a query keeps titles that contain it,
/// case-insensitively.
/// </summary>
[Operation("ai.conversations.list", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresTenant(TenantPermissions.ConversationsRead)]
[MessagePackObject]
public sealed record ListConversationsRequest : IOperation<ListConversationsResponse>
{
    public const int MaximumQueryLength = 200, MaximumCursorLength = 200, MaximumLimit = 100;

    [Key(0)] public string? Query { get; init; }
    [Key(1)] public string? Cursor { get; init; }
    [Key(2)] public int Limit { get; init; } = 50;
    [Key(3)] public AiConversationSourceFilter Source { get; init; } = AiConversationSourceFilter.Web;

    public void Validate()
    {
        if (Query is { Length: > MaximumQueryLength } || Query?.Any(char.IsControl) == true || Cursor is { Length: 0 or > MaximumCursorLength }
            || Limit is < 1 or > MaximumLimit || !Enum.IsDefined(Source))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A query has at most {MaximumQueryLength} characters without control characters, a cursor comes from a previous page and a page holds 1–{MaximumLimit} conversations.");
    }
}

[MessagePackObject]
public sealed record ListConversationsResponse
{
    [Key(0)] public required IReadOnlyList<AiConversationSummary> Conversations { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

/// <summary>
/// One of the caller's conversations with a page of its messages, oldest first, each with its runs: the latest messages, or with
/// <see cref="BeforeOrdinal"/> the messages before that ordinal. A page's <see cref="GetConversationResponse.EarlierBeforeOrdinal"/> requests
/// the page before it. Repository and saved context names, and
/// the repository names of evidence, are given only for those the caller can read now. Through an integration it reads only conversations
/// whose runs started through the same installation, while the installation is active.
/// </summary>
[Operation("ai.conversations.get", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.Integrations)]
[RequiresTenant(TenantPermissions.ConversationsRead)]
[MessagePackObject]
public sealed record GetConversationRequest : IOperation<GetConversationResponse>
{
    public const int MaximumLimit = 50;

    [Key(0)] public required Guid ConversationId { get; init; }
    [Key(1)] public int? BeforeOrdinal { get; init; }
    [Key(2)] public int Limit { get; init; } = 20;

    public void Validate()
    {
        if (ConversationId == Guid.Empty || BeforeOrdinal < 2 || Limit is < 1 or > MaximumLimit)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A conversation read names its conversation, an ordinal after the first message to page before and 1–{MaximumLimit} messages.");
    }
}

[MessagePackObject]
public sealed record GetConversationResponse
{
    [Key(0)] public required AiConversationSummary Conversation { get; init; }
    [Key(1)] public required IReadOnlyList<AiConversationMessage> Messages { get; init; }
    /// <summary>The <see cref="GetConversationRequest.BeforeOrdinal"/> of the previous page; null when this page starts with the first message.</summary>
    [Key(2)] public int? EarlierBeforeOrdinal { get; init; }
}

/// <summary>A user message as it was sent: its text, profile version, sources and context references, and its runs, oldest first.</summary>
[MessagePackObject]
public sealed record AiConversationMessage
{
    [Key(0)] public required Guid MessageId { get; init; }
    [Key(1)] public required Guid ClientMessageId { get; init; }
    [Key(2)] public required int Ordinal { get; init; }
    [Key(3)] public required string Text { get; init; }
    [Key(4)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(5)] public required Guid ProfileId { get; init; }
    [Key(6)] public required int ProfileVersion { get; init; }
    /// <summary>The profile's name; null once the profile is deleted.</summary>
    [Key(7)] public string? ProfileName { get; init; }
    [Key(8)] public required AiMessageSources Sources { get; init; }
    [Key(9)] public required IReadOnlyList<AiContextReference> ContextReferences { get; init; }
    [Key(10)] public required IReadOnlyList<AiConversationRun> Runs { get; init; }
}

[MessagePackObject]
public sealed record AiMessageSources
{
    [Key(0)] public required AiSourceMode Mode { get; init; }
    [Key(1)] public required IReadOnlyList<AiSelectedRepository> Repositories { get; init; }
    [Key(2)] public required IReadOnlyList<AiSelectedContext> SavedContexts { get; init; }
}

/// <summary>A selected repository; a null name means the caller cannot read it now.</summary>
[MessagePackObject]
public sealed record AiSelectedRepository
{
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public string? Name { get; init; }
}

/// <summary>A selected saved context; a null name means it no longer exists.</summary>
[MessagePackObject]
public sealed record AiSelectedContext
{
    [Key(0)] public required Guid ContextId { get; init; }
    [Key(1)] public string? Name { get; init; }
}

/// <summary>
/// One run of a message: its profile, status and outcome, the journal sequence it reached, the root agent's answer (the text of its last step
/// that wrote any, when no later step called tools), the text of its other steps, the evidence its tools returned or its answer cited, its
/// tool invocations and the artifacts it returned. A retry can use another profile than the message was sent with.
/// </summary>
[MessagePackObject]
public sealed record AiConversationRun
{
    [Key(0)] public required Guid RunId { get; init; }
    [Key(1)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(2)] public DateTimeOffset? CompletedAt { get; init; }
    [Key(3)] public required AiRunStatus Status { get; init; }
    [Key(4)] public AiRunOutcome? Outcome { get; init; }
    [Key(5)] public string? FailureCategory { get; init; }
    [Key(6)] public required long LastEventSequence { get; init; }
    [Key(7)] public string? Answer { get; init; }
    [Key(8)] public required IReadOnlyList<AiConversationEvidence> Evidence { get; init; }
    [Key(9)] public required IReadOnlyList<AiRunTool> Tools { get; init; }
    /// <summary>The text the root agent wrote in its steps other than the answer, by step.</summary>
    [Key(10)] public required IReadOnlyList<AiRunStepText> Steps { get; init; }
    [Key(11)] public required Guid ProfileId { get; init; }
    /// <summary>The profile's name; null once the profile is deleted.</summary>
    [Key(12)] public string? ProfileName { get; init; }
    /// <summary>The answer, citations and usage of an ended run; null while it runs.</summary>
    [Key(13)] public AiRunCompletion? Completion { get; init; }
    /// <summary>The file versions the run returned as artifacts, in the order it returned them.</summary>
    [Key(14)] public required IReadOnlyList<AiRunArtifact> Artifacts { get; init; }
}

/// <summary>A file version a run returned to the user as an artifact, with the name the agent gave it.</summary>
[MessagePackObject]
public sealed record AiRunArtifact
{
    [Key(0)] public required Guid ArtifactId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required string Path { get; init; }
    [Key(3)] public required int Version { get; init; }
    [Key(4)] public required string MediaType { get; init; }
    [Key(5)] public required long Size { get; init; }
}

/// <summary>Text the root agent wrote in one step.</summary>
[MessagePackObject]
public sealed record AiRunStepText
{
    [Key(0)] public required int StepNumber { get; init; }
    [Key(1)] public required string Text { get; init; }
}

/// <summary>
/// A thing a run's tools returned or its answer cited, under its citation key, which is the same in every run of the conversation: what its
/// citations and its Sources list resolve. A repository, file or directory, a finding by its repository and number, or an advisory by its ID.
/// </summary>
[MessagePackObject]
public sealed record AiConversationEvidence
{
    [Key(0)] public required string Key { get; init; }
    [Key(1)] public required AiContextReferenceKind Kind { get; init; }
    /// <summary>Null for an advisory.</summary>
    [Key(2)] public long? RepositoryId { get; init; }
    /// <summary>The repository's name; null when the caller cannot read it now.</summary>
    [Key(3)] public string? RepositoryName { get; init; }
    [Key(4)] public string? Revision { get; init; }
    [Key(5)] public string? Path { get; init; }
    [Key(6)] public string? AdvisoryId { get; init; }
    [Key(7)] public long? FindingId { get; init; }
}

/// <summary>
/// A thing a run's tools returned or its answer cited: a repository, a file or directory at a revision, a finding or an advisory, under its
/// citation key, which is the same in every run of the conversation. <see cref="Occurrences"/> are the run's tool calls that returned it; <see cref="Cited"/> when the
/// run's answer cites it, with the lines its citations point to.
/// </summary>
[MessagePackObject]
public sealed record AiRunEvidence
{
    [Key(0)] public required string Key { get; init; }
    [Key(1)] public required AiContextReferenceKind Kind { get; init; }
    /// <summary>Null for an advisory.</summary>
    [Key(2)] public long? RepositoryId { get; init; }
    /// <summary>The repository's name; null when the caller cannot read it now.</summary>
    [Key(3)] public string? RepositoryName { get; init; }
    [Key(4)] public string? Revision { get; init; }
    [Key(5)] public string? Path { get; init; }
    /// <summary>Lines in the file, once a read returned it.</summary>
    [Key(6)] public int? LineCount { get; init; }
    [Key(7)] public required IReadOnlyList<AiEvidenceOccurrence> Occurrences { get; init; }
    [Key(8)] public required bool Cited { get; init; }
    [Key(9)] public required IReadOnlyList<AiLineRange> CitedLines { get; init; }
    [Key(10)] public string? AdvisoryId { get; init; }
    [Key(11)] public long? FindingId { get; init; }
}

/// <summary>A tool call's return of an evidence item: its rank in the result and the lines the result showed.</summary>
[MessagePackObject]
public sealed record AiEvidenceOccurrence
{
    [Key(0)] public required Guid ToolInvocationId { get; init; }
    [Key(1)] public required int Rank { get; init; }
    [Key(2)] public required IReadOnlyList<AiLineRange> Lines { get; init; }
}

/// <summary>One-based inclusive lines of a file.</summary>
[MessagePackObject]
public sealed record AiLineRange
{
    [Key(0)] public required int Start { get; init; }
    [Key(1)] public required int End { get; init; }
}

public enum AiRunToolKind { Core = 0, Delegate = 1, Client = 2 }
public enum AiRunToolState { Started = 0, Completed = 1, Failed = 2 }

/// <summary>
/// A tool invocation of the run, by the root agent or a subagent, with the model's arguments shortened for display. <see cref="StepNumber"/>
/// is the root agent's step that made the call, or that started the subagent which made it.
/// </summary>
[MessagePackObject]
public sealed record AiRunTool
{
    public const int MaximumArgumentsLength = 2000;

    [Key(0)] public required Guid ToolInvocationId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required AiRunToolKind Kind { get; init; }
    [Key(3)] public required AiRunToolState State { get; init; }
    [Key(4)] public string? ErrorCode { get; init; }
    [Key(5)] public int? ResultCount { get; init; }
    [Key(6)] public required DateTimeOffset StartedAt { get; init; }
    [Key(7)] public DateTimeOffset? CompletedAt { get; init; }
    [Key(8)] public required bool Subagent { get; init; }
    [Key(9)] public string? Arguments { get; init; }
    [Key(10)] public required int StepNumber { get; init; }
}

/// <summary>Renames one of the caller's conversations.</summary>
[Operation("ai.conversations.rename", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ConversationsWrite)]
[MessagePackObject]
public sealed record RenameConversationRequest : IOperation<RenameConversationResponse>
{
    [Key(0)] public required Guid ConversationId { get; init; }
    [Key(1)] public required string Title { get; init; }
    [Key(2)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        if (ConversationId == Guid.Empty || ExpectedRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A conversation and its expected revision are required.");
        AiRules.Name(Title);
    }
}

[MessagePackObject]
public sealed record RenameConversationResponse
{
    [Key(0)] public required long Revision { get; init; }
}

/// <summary>
/// Deletes one of the caller's conversations: it no longer appears or accepts messages. A run in progress is cancelled in the same
/// transaction, as <c>ai.runs.cancel</c> does.
/// </summary>
[Operation("ai.conversations.delete", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresTenant(TenantPermissions.ConversationsWrite)]
[MessagePackObject]
public sealed record DeleteConversationRequest : IOperation<DeleteConversationResponse>
{
    [Key(0)] public required Guid ConversationId { get; init; }

    public void Validate()
    {
        if (ConversationId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A conversation ID is required.");
    }
}

[MessagePackObject]
public sealed record DeleteConversationResponse
{
    /// <summary>The cancellation of the run that was in progress, if any.</summary>
    [Key(0)] public CancelAgentRunOutcome? RunCancellation { get; init; }
}

/// <summary>Published when a conversation is deleted, whatever its source.</summary>
[Message("ai.conversation_deleted")]
public sealed record ConversationDeleted : IEvent
{
    public required Guid TenantId { get; init; }
    public required Guid ConversationId { get; init; }
}
