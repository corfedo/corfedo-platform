using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of sending messages, profiles, usage and conversations. Repository IDs and revisions are decimal strings; amounts are US
// dollars.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAiSourceMode>))]
public enum BrowserAiSourceMode
{
    [JsonStringEnumMemberName("all")] All,
    [JsonStringEnumMemberName("only")] Only
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAiReferenceKind>))]
public enum BrowserAiReferenceKind
{
    [JsonStringEnumMemberName("repository")] Repository,
    [JsonStringEnumMemberName("source")] Source,
    [JsonStringEnumMemberName("symbol")] Symbol,
    [JsonStringEnumMemberName("directory")] Directory,
    [JsonStringEnumMemberName("quote")] Quote,
    [JsonStringEnumMemberName("diagram_node")] DiagramNode,
    [JsonStringEnumMemberName("search")] Search,
    [JsonStringEnumMemberName("finding")] Finding,
    [JsonStringEnumMemberName("advisory")] Advisory,
    [JsonStringEnumMemberName("package")] Package
}

/// <summary>The sources a message's run may read: all the actor's sources, or only the selected repositories and saved contexts.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiSources
{
    public required BrowserAiSourceMode Mode { get; init; }
    public IReadOnlyList<string> RepositoryIds { get; init; } = [];
    public IReadOnlyList<Guid> SavedContextIds { get; init; } = [];
}

/// <summary>
/// A typed reference a message is about, with its display label. Repository kinds and findings name the repository; a quote carries its
/// text and a diagram node its diagram's title, each from a message or a run of the same conversation; a search carries its query and
/// case sensitivity; an advisory its ID; a package its ecosystem, name and optional version.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiContextReference
{
    public required BrowserAiReferenceKind Kind { get; init; }
    public string? RepositoryId { get; init; }
    public string? Revision { get; init; }
    public string? Path { get; init; }
    public int? StartLine { get; init; }
    public int? EndLine { get; init; }
    public int? SymbolOrdinal { get; init; }
    public required string Label { get; init; }
    public string? Text { get; init; }
    public Guid? MessageId { get; init; }
    public Guid? RunId { get; init; }
    public string? Title { get; init; }
    public bool? CaseSensitive { get; init; }
    public string? FindingId { get; init; }
    public string? AdvisoryId { get; init; }
    public BrowserDependencyEcosystem? Ecosystem { get; init; }
    public string? PackageName { get; init; }
    public string? Version { get; init; }
}

/// <summary>Starts another run for the message of an ended run with the profile chosen for the next message.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAgentRunRetry
{
    public required Guid ProfileId { get; init; }
}

/// <summary>Sends a message and starts its run; the client message ID makes a resend return the same message and run.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAgentRunStart
{
    public Guid? ConversationId { get; init; }
    public required Guid ClientMessageId { get; init; }
    public required string Text { get; init; }
    public required Guid ProfileId { get; init; }
    public BrowserAiSources? Sources { get; init; }
    public IReadOnlyList<BrowserAiContextReference> ContextReferences { get; init; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAgentRunStartOutcome>))]
public enum BrowserAgentRunStartOutcome
{
    [JsonStringEnumMemberName("started")] Started,
    [JsonStringEnumMemberName("limit_exceeded")] LimitExceeded,
    [JsonStringEnumMemberName("other_source")] OtherSource,
    [JsonStringEnumMemberName("profile_unavailable")] ProfileUnavailable,
    [JsonStringEnumMemberName("no_profile")] NoProfile,
    [JsonStringEnumMemberName("conversation_busy")] ConversationBusy,
    [JsonStringEnumMemberName("client_message_conflict")] ClientMessageConflict
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAiLimitScope>))]
public enum BrowserAiLimitScope
{
    [JsonStringEnumMemberName("actor")] Actor,
    [JsonStringEnumMemberName("tenant")] Tenant
}

/// <summary>The monthly spending limit that prevented a start, and when it resets.</summary>
public sealed record BrowserAiLimit
{
    public required BrowserAiLimitScope Scope { get; init; }
    public required DateTimeOffset ResetsAt { get; init; }
}

/// <summary>A started (or repeated) run, or the limit that prevented it, which then stored nothing.</summary>
public sealed record BrowserAgentRunStarted
{
    public required BrowserAgentRunStartOutcome Outcome { get; init; }
    public Guid? ConversationId { get; init; }
    public Guid? MessageId { get; init; }
    public Guid? RunId { get; init; }
    public BrowserAiLimit? Limit { get; init; }
}

/// <summary>A profile the actor may use: its current version's description, model and tools.</summary>
/// <summary>A profile the member may choose; an unusable profile cannot start runs right now.</summary>
public sealed record BrowserAiProfile
{
    public required Guid ProfileId { get; init; }
    public required string Name { get; init; }
    public required int Version { get; init; }
    public required string Description { get; init; }
    public required string Model { get; init; }
    public required IReadOnlyList<string> Tools { get; init; }
    public required bool IsDefault { get; init; }
    public required bool Usable { get; init; }
}

public sealed record BrowserAiProfiles
{
    public required IReadOnlyList<BrowserAiProfile> Profiles { get; init; }
}

/// <summary>The actor's spend in the current UTC month against its effective limit, and whether the workspace's limit is reached.</summary>
public sealed record BrowserAiUsage
{
    public required DateTimeOffset MonthStart { get; init; }
    public required DateTimeOffset ResetsAt { get; init; }
    public required decimal Amount { get; init; }
    public decimal? Limit { get; init; }
    public required bool TenantLimitReached { get; init; }
}

/// <summary>Where a conversation started and continues; Slack, Teams and API conversations are read-only in Web.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserConversationSource>))]
public enum BrowserConversationSource { Web, Slack, Api, Teams }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserConversationSourceFilter>))]
public enum BrowserConversationSourceFilter { Web, Slack, Api, All, Teams }

public sealed record BrowserConversationSummary
{
    public required Guid ConversationId { get; init; }
    public required string Title { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastActivityAt { get; init; }
    public required bool Running { get; init; }
    public required string Revision { get; init; }
    public required BrowserConversationSource Source { get; init; }
}

public sealed record BrowserConversationPage
{
    public required IReadOnlyList<BrowserConversationSummary> Conversations { get; init; }
    public string? NextCursor { get; init; }
}

/// <summary>A page of a conversation's messages, oldest first; <see cref="EarlierBeforeOrdinal"/> requests the page before it.</summary>
public sealed record BrowserConversation
{
    public required BrowserConversationSummary Conversation { get; init; }
    public required IReadOnlyList<BrowserConversationMessage> Messages { get; init; }
    public int? EarlierBeforeOrdinal { get; init; }
}

public sealed record BrowserConversationMessage
{
    public required Guid MessageId { get; init; }
    public required Guid ClientMessageId { get; init; }
    public required int Ordinal { get; init; }
    public required string Text { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required Guid ProfileId { get; init; }
    public required int ProfileVersion { get; init; }
    public string? ProfileName { get; init; }
    public required BrowserMessageSources Sources { get; init; }
    public required IReadOnlyList<BrowserAiContextReference> ContextReferences { get; init; }
    public required IReadOnlyList<BrowserConversationRun> Runs { get; init; }
}

/// <summary>A message's sources as sent; a null name is a source the actor cannot read now.</summary>
public sealed record BrowserMessageSources
{
    public required BrowserAiSourceMode Mode { get; init; }
    public required IReadOnlyList<BrowserSelectedRepository> Repositories { get; init; }
    public required IReadOnlyList<BrowserSelectedContext> SavedContexts { get; init; }
}

public sealed record BrowserSelectedRepository
{
    public required string RepositoryId { get; init; }
    public string? Name { get; init; }
}

public sealed record BrowserSelectedContext
{
    public required Guid ContextId { get; init; }
    public string? Name { get; init; }
}

/// <summary>
/// A run of a message with its answer, the text of its other steps, its evidence, its tool invocations and the artifacts it returned; a run
/// in progress continues on its event stream.
/// </summary>
public sealed record BrowserConversationRun
{
    public required Guid RunId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public required BrowserAgentRunStatus Status { get; init; }
    public BrowserAgentRunOutcome? Outcome { get; init; }
    public string? FailureCategory { get; init; }
    public required long LastEventSequence { get; init; }
    public string? Answer { get; init; }
    public required IReadOnlyList<BrowserConversationEvidence> Evidence { get; init; }
    public required IReadOnlyList<BrowserRunTool> Tools { get; init; }
    public required IReadOnlyList<BrowserRunStepText> Steps { get; init; }
    public required Guid ProfileId { get; init; }
    /// <summary>The profile's name; null once the profile is deleted.</summary>
    public string? ProfileName { get; init; }
    /// <summary>The file versions the run returned as artifacts, in the order it returned them.</summary>
    public required IReadOnlyList<BrowserRunArtifact> Artifacts { get; init; }
}

/// <summary>A file version of the conversation that a run returned to the user as an artifact, with the name the agent gave it.</summary>
public sealed record BrowserRunArtifact
{
    public required Guid ArtifactId { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required int Version { get; init; }
    public required string MediaType { get; init; }
    public required long Size { get; init; }
}

/// <summary>Text the root agent wrote in one step that is not the answer.</summary>
public sealed record BrowserRunStepText
{
    public required int StepNumber { get; init; }
    public required string Text { get; init; }
}

/// <summary>
/// A thing the run's tools returned or its answer cited, keyed by its citation key, which is the same in every run of the conversation; a
/// null repository name means the actor cannot read it now.
/// </summary>
public sealed record BrowserConversationEvidence
{
    public required string Key { get; init; }
    public required BrowserAiReferenceKind Kind { get; init; }
    // Null for an advisory.
    public string? RepositoryId { get; init; }
    public string? RepositoryName { get; init; }
    public string? Revision { get; init; }
    public string? Path { get; init; }
    public string? AdvisoryId { get; init; }
    public string? FindingId { get; init; }
}

/// <summary>
/// A thing the run's tools returned or its answer cited, keyed by its citation key, which is the same in every run of the conversation; a
/// null repository name means the actor cannot read it now.
/// </summary>
public sealed record BrowserRunEvidence
{
    public required string Key { get; init; }
    public required BrowserAiReferenceKind Kind { get; init; }
    // Null for an advisory.
    public string? RepositoryId { get; init; }
    public string? RepositoryName { get; init; }
    public string? Revision { get; init; }
    public string? Path { get; init; }
    public string? AdvisoryId { get; init; }
    public string? FindingId { get; init; }
    public int? LineCount { get; init; }
    public required IReadOnlyList<BrowserEvidenceOccurrence> Occurrences { get; init; }
    public required bool Cited { get; init; }
    public required IReadOnlyList<BrowserLineRange> CitedLines { get; init; }
}

/// <summary>A tool call's return of an evidence item, with the lines the result showed.</summary>
public sealed record BrowserEvidenceOccurrence
{
    public required Guid ToolInvocationId { get; init; }
    public required int Rank { get; init; }
    public required IReadOnlyList<BrowserLineRange> Lines { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserRunToolKind>))]
public enum BrowserRunToolKind
{
    [JsonStringEnumMemberName("core")] Core,
    [JsonStringEnumMemberName("delegate")] Delegate,
    [JsonStringEnumMemberName("client")] Client
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserRunToolState>))]
public enum BrowserRunToolState
{
    [JsonStringEnumMemberName("started")] Started,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed
}

public sealed record BrowserRunTool
{
    public required Guid ToolInvocationId { get; init; }
    public required string Name { get; init; }
    public required BrowserRunToolKind Kind { get; init; }
    public required BrowserRunToolState State { get; init; }
    public string? ErrorCode { get; init; }
    public int? ResultCount { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public required bool Subagent { get; init; }
    /// <summary>The model's arguments as JSON text, shortened for display.</summary>
    public string? Arguments { get; init; }
    /// <summary>The root agent's step that made the call, or that started the subagent which made it.</summary>
    public required int StepNumber { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserConversationRename
{
    public required string Title { get; init; }
    public required string ExpectedRevision { get; init; }
}

public sealed record BrowserConversationRenamed
{
    public required string Revision { get; init; }
}

/// <summary>A deleted conversation, with the cancellation of its run in progress, if it had one.</summary>
public sealed record BrowserConversationDeleted
{
    public BrowserCancelAgentRunOutcome? RunCancellation { get; init; }
}

/// <summary>A conversation's files, each with every version, newest first.</summary>
public sealed record BrowserConversationFiles
{
    public required IReadOnlyList<BrowserConversationFile> Files { get; init; }
}

public sealed record BrowserConversationFile
{
    public required string Path { get; init; }
    public required IReadOnlyList<BrowserConversationFileVersion> Versions { get; init; }
}

/// <summary>A version of a conversation file, and the run and message whose answer wrote it.</summary>
public sealed record BrowserConversationFileVersion
{
    public required int Version { get; init; }
    public required string MediaType { get; init; }
    public required long Size { get; init; }
    public required int LineCount { get; init; }
    public required DateTimeOffset WrittenAt { get; init; }
    public Guid? RunId { get; init; }
    public int? MessageOrdinal { get; init; }
}
