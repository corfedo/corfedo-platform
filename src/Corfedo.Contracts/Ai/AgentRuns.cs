using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using MessagePack;

namespace Corfedo.Contracts.Ai;

public enum AiSourceMode { All = 0, Only = 1 }

/// <summary>The sources a run may read: all the actor's sources, or only the selected repositories and saved contexts.</summary>
[MessagePackObject]
public sealed record AiSourceRestriction
{
    public const int MaximumRepositories = ResourceKindSelection.MaximumResources, MaximumSavedContexts = 100;

    [Key(0)] public required AiSourceMode Mode { get; init; }
    [Key(1)] public IReadOnlyList<long> RepositoryIds { get; init; } = [];
    [Key(2)] public IReadOnlyList<Guid> SavedContextIds { get; init; } = [];

    public static AiSourceRestriction All { get; } = new() { Mode = AiSourceMode.All };

    public void Validate()
    {
        if (!Enum.IsDefined(Mode) || RepositoryIds is null || SavedContextIds is null || RepositoryIds.Count > MaximumRepositories
            || SavedContextIds.Count > MaximumSavedContexts || RepositoryIds.Any(x => x <= 0) || SavedContextIds.Any(x => x == Guid.Empty)
            || RepositoryIds.Distinct().Count() != RepositoryIds.Count || SavedContextIds.Distinct().Count() != SavedContextIds.Count
            || (Mode == AiSourceMode.All && (RepositoryIds.Count != 0 || SavedContextIds.Count != 0))
            || (Mode == AiSourceMode.Only && RepositoryIds.Count + SavedContextIds.Count == 0))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Sources are all, or only distinct selected repositories and saved contexts, at least one of them.");
    }
}

public enum AiContextReferenceKind
{
    Repository = 0,
    Source = 1,
    Symbol = 2,
    Directory = 3,
    Quote = 5,
    DiagramNode = 6,
    Search = 7,
    Finding = 8,
    Advisory = 9,
    Package = 10
}

/// <summary>
/// A typed reference the message is about, with its display label; it tells the agent where to look and grants nothing. Each kind has its
/// own identity fields and no others:
/// <list type="bullet">
/// <item>repository, source, symbol and directory: the repository, and the revision and path of the located kinds, a line range of a
/// source or symbol and the ordinal of a symbol;</item>
/// <item>quote: <see cref="Text"/> quoted from a message (<see cref="MessageId"/>) or a run's answer (<see cref="RunId"/>) of the same
/// conversation;</item>
/// <item>diagram node: the node's <see cref="Label"/> and the diagram's <see cref="Title"/>, from a message or a run's answer as for a quote;</item>
/// <item>search: the query <see cref="Text"/> with its qualifiers, which are its scope, and case sensitivity;</item>
/// <item>finding: the repository and the finding; advisory: the advisory ID; package: the ecosystem, package name and an optional version.</item>
/// </list>
/// </summary>
[MessagePackObject]
public sealed record AiContextReference
{
    public const int MaximumLabelLength = 512, MaximumQuoteLength = 4_000, MaximumAdvisoryIdLength = 128, MaximumPackageNameLength = 512,
        MaximumVersionLength = 256;

    [Key(0)] public required AiContextReferenceKind Kind { get; init; }
    [Key(1)] public long? RepositoryId { get; init; }
    [Key(2)] public string? Revision { get; init; }
    [Key(3)] public string? Path { get; init; }
    [Key(4)] public int? StartLine { get; init; }
    [Key(5)] public int? EndLine { get; init; }
    [Key(6)] public int? SymbolOrdinal { get; init; }
    [Key(7)] public required string Label { get; init; }
    [Key(8)] public string? Text { get; init; }
    [Key(9)] public Guid? MessageId { get; init; }
    [Key(10)] public Guid? RunId { get; init; }
    [Key(11)] public string? Title { get; init; }
    [Key(13)] public bool? CaseSensitive { get; init; }
    [Key(14)] public long? FindingId { get; init; }
    [Key(15)] public string? AdvisoryId { get; init; }
    [Key(16)] public DependencyEcosystem? Ecosystem { get; init; }
    [Key(17)] public string? PackageName { get; init; }
    [Key(18)] public string? Version { get; init; }

    public void Validate()
    {
        if (!Enum.IsDefined(Kind) || !Bounded(Label, MaximumLabelLength) || !Valid())
            throw new OperationFailure(FailureCode.InvalidArgument, "A context reference has the identity fields of its kind and a label.");
    }

    private bool Valid()
    {
        var code = Kind is AiContextReferenceKind.Repository or AiContextReferenceKind.Source or AiContextReferenceKind.Symbol
            or AiContextReferenceKind.Directory;
        var located = code && Kind != AiContextReferenceKind.Repository;
        var lines = Kind is AiContextReferenceKind.Source or AiContextReferenceKind.Symbol;
        var quoted = Kind is AiContextReferenceKind.Quote or AiContextReferenceKind.DiagramNode;

        // Each identity field is present exactly for the kinds that carry it, and within its bounds.
        if ((code || Kind == AiContextReferenceKind.Finding) != (RepositoryId is not null) || RepositoryId <= 0
            || located != (Path is not null) || (Path is not null && !Bounded(Path, 1024))
            || located != (Revision is not null)
            || (Revision is not null && (Revision.Length is < 7 or > 64 || !Revision.All(Uri.IsHexDigit)))
            || (StartLine is null) != (EndLine is null) || StartLine < 1 || EndLine < StartLine || (StartLine is not null && !lines)
            || (SymbolOrdinal is not null) != (Kind == AiContextReferenceKind.Symbol) || SymbolOrdinal < 0
            || quoted != (MessageId is not null || RunId is not null) || (MessageId is not null && RunId is not null)
            || MessageId == Guid.Empty || RunId == Guid.Empty
            || (Kind == AiContextReferenceKind.DiagramNode) != (Title is not null) || (Title is not null && !Bounded(Title, MaximumLabelLength))
            || (Kind is AiContextReferenceKind.Quote or AiContextReferenceKind.Search) != (Text is not null)
            || (Kind == AiContextReferenceKind.Quote && !Bounded(Text!, MaximumQuoteLength, lines: true))
            || (Kind == AiContextReferenceKind.Search && !Bounded(Text!, CodeReadLimits.MaximumQueryTextLength))
            || (Kind == AiContextReferenceKind.Search) != (CaseSensitive is not null)
            || (Kind == AiContextReferenceKind.Finding) != (FindingId is not null) || FindingId <= 0
            || (Kind == AiContextReferenceKind.Advisory) != (AdvisoryId is not null)
            || (AdvisoryId is not null && (AdvisoryId.Length is 0 or > MaximumAdvisoryIdLength
                || !AdvisoryId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-')))
            || (Kind == AiContextReferenceKind.Package) != (Ecosystem is not null) || (Ecosystem is { } ecosystem && !Enum.IsDefined(ecosystem))
            || (Kind == AiContextReferenceKind.Package) != (PackageName is not null)
            || (PackageName is not null && !Bounded(PackageName, MaximumPackageNameLength))
            || (Version is not null && (Kind != AiContextReferenceKind.Package || !Bounded(Version, MaximumVersionLength))))
            return false;

        return true;
    }

    // Non-blank text of at most `length` characters without control characters; a quote may span lines.
    private static bool Bounded(string? value, int length, bool lines = false) =>
        value is not null && value.Length <= length && !string.IsNullOrWhiteSpace(value) && !value.Any(c => char.IsControl(c) && !(lines && c is '\n' or '\t'));
}

/// <summary>Lowers the profile's budgets for one run; a value above the profile's is rejected.</summary>
[MessagePackObject]
public sealed record AiRunLimits
{
    [Key(0)] public int? ModelCallBudget { get; init; }
    [Key(1)] public int? DeadlineSeconds { get; init; }
    [Key(2)] public decimal? CostCap { get; init; }
    [Key(3)] public int? MaximumSubagentDepth { get; init; }
    [Key(4)] public int? MaximumSubagentFanOut { get; init; }
    [Key(5)] public int? ToolCallsPerResponse { get; init; }
    [Key(6)] public int? OutputTokensPerCall { get; init; }
    [Key(7)] public int? ScriptCallsPerRun { get; init; }

    public void Validate()
    {
        if (ModelCallBudget < 1 || DeadlineSeconds < 10 || MaximumSubagentDepth < 0 || MaximumSubagentFanOut < 0 || ToolCallsPerResponse < 1
            || OutputTokensPerCall < 1 || ScriptCallsPerRun < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "Run limits are positive.");
        AiRules.Amount(CostCap);
    }
}

/// <summary>
/// A tool the caller runs in its own environment, declared for one run: a provider-compatible name, a description and a JSON Schema
/// 2020-12 object schema for its parameters. The model may call it; the caller submits each result.
/// </summary>
[MessagePackObject]
public sealed record AiClientTool
{
    public const int MaximumNameLength = 64, MaximumDescriptionBytes = 1024, MaximumSchemaBytes = 8 * 1024;

    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required string Description { get; init; }
    [Key(2)] public required string ParametersSchema { get; init; }

    public void Validate()
    {
        if (Name is null || Name.Length is 0 or > MaximumNameLength || !Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            || Description is null || Description.Trim().Length == 0 || System.Text.Encoding.UTF8.GetByteCount(Description) > MaximumDescriptionBytes
            || ParametersSchema is null || System.Text.Encoding.UTF8.GetByteCount(ParametersSchema) > MaximumSchemaBytes)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A client tool has a name of 1–{MaximumNameLength} letters, digits, '_' or '-', a description of at most {MaximumDescriptionBytes} bytes"
                + $" and a parameter schema of at most {MaximumSchemaBytes} bytes.");
    }
}

/// <summary>
/// Sends a user message and starts its run. The client message ID is the idempotency key: a repeat of the same request returns the existing
/// message and its latest run. Without a conversation, the message starts a new conversation; without a profile, it uses the tenant's default
/// profile.
/// </summary>
[Operation("ai.runs.start", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.Integrations)]
[RequiresTenant(TenantPermissions.AiInvoke | TenantPermissions.ConversationsWrite)]
[MessagePackObject]
public sealed record StartAgentRunRequest : IOperation<StartAgentRunResponse>
{
    public const int MaximumTextLength = 100_000, MaximumContextReferences = 32, MaximumTools = 16, MaximumClientTools = 16, MaximumOutputSchemaBytes = 32 * 1024;

    [Key(0)] public Guid? ConversationId { get; init; }
    [Key(1)] public required Guid ClientMessageId { get; init; }
    [Key(2)] public required string Text { get; init; }
    /// <summary>The profile; null uses the tenant's default profile at the first start.</summary>
    [Key(3)] public Guid? ProfileId { get; init; }
    [Key(4)] public AiSourceRestriction Sources { get; init; } = AiSourceRestriction.All;
    [Key(5)] public IReadOnlyList<AiContextReference> ContextReferences { get; init; } = [];
    [Key(6)] public AiRunLimits? Limits { get; init; }
    /// <summary>Narrows the profile's tools for this run; null offers the profile's tools.</summary>
    [Key(7)] public IReadOnlyList<string>? Tools { get; init; }
    /// <summary>Tools the caller runs, offered after the core tools in this order; their names differ from core tool names.</summary>
    [Key(8)] public IReadOnlyList<AiClientTool> ClientTools { get; init; } = [];
    /// <summary>
    /// A JSON Schema 2020-12 with local references only that the final answer conforms to; the answer is then only that JSON value. Null
    /// answers in Markdown.
    /// </summary>
    [Key(9)] public string? OutputSchema { get; init; }

    public void Validate()
    {
        if (ConversationId == Guid.Empty || ClientMessageId == Guid.Empty || ProfileId == Guid.Empty || Text is null
            || Text.Length is 0 or > MaximumTextLength || string.IsNullOrWhiteSpace(Text) || Sources is null || ContextReferences is null
            || ContextReferences.Count > MaximumContextReferences || ContextReferences.Any(x => x is null)
            || (Tools is not null && (Tools.Count > MaximumTools || Tools.Any(string.IsNullOrEmpty)))
            || ClientTools is null || ClientTools.Count > MaximumClientTools || ClientTools.Any(x => x is null)
            || ClientTools.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != ClientTools.Count
            || (OutputSchema is not null && System.Text.Encoding.UTF8.GetByteCount(OutputSchema) > MaximumOutputSchemaBytes))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A message has a client message ID, 1–{MaximumTextLength} characters of text, at most {MaximumContextReferences} context references,"
                + $" at most {MaximumClientTools} client tools with distinct names and an output schema of at most {MaximumOutputSchemaBytes} bytes.");
        Sources.Validate();
        foreach (var tool in ClientTools) tool.Validate();
        foreach (var reference in ContextReferences) reference.Validate();
        Limits?.Validate();
    }
}

/// <summary>
/// Outcomes that started nothing and stored nothing: OtherSource, the conversation continues where it started, such as a Slack thread;
/// ProfileUnavailable, the profile was deleted or the actor may not use it; NoProfile, no profile was named and the tenant has no default;
/// ConversationBusy, a run of the conversation is in progress; ClientMessageConflict, the client message ID belongs to another request.
/// </summary>
public enum StartAgentRunOutcome
{
    Started = 0,
    LimitExceeded = 1,
    OtherSource = 2,
    ProfileUnavailable = 3,
    NoProfile = 4,
    ConversationBusy = 5,
    ClientMessageConflict = 6
}

/// <summary>A monthly spending limit that blocks a start, and when the month's spend resets.</summary>
[MessagePackObject]
public sealed record AiLimitExceeded
{
    [Key(0)] public required AiLimitScope Scope { get; init; }
    [Key(1)] public required DateTimeOffset ResetsAt { get; init; }
}

/// <summary>
/// A started (or repeated) run, with the journal sequence a reader continues after; or the limit that prevented the start, which then
/// stored nothing.
/// </summary>
[MessagePackObject]
public sealed record StartAgentRunResponse
{
    [Key(0)] public required StartAgentRunOutcome Outcome { get; init; }
    [Key(1)] public Guid? ConversationId { get; init; }
    [Key(2)] public Guid? MessageId { get; init; }
    [Key(3)] public Guid? RunId { get; init; }
    [Key(4)] public long AfterSequence { get; init; }
    [Key(5)] public AiLimitExceeded? Limit { get; init; }
    /// <summary>The profile the message was sent with.</summary>
    [Key(6)] public Guid? ProfileId { get; init; }
}

/// <summary>
/// Starts another run for the message of one of the actor's ended runs, the latest message of its conversation: with the message's text,
/// sources and context references, and the named profile (the one chosen for the next message, not necessarily the message's) at its current
/// version with its budgets. Limits, tool choices, client tools and the
/// output schema of the earlier start are not repeated. A repeat after the message has a later run returns that run.
/// </summary>
[Operation("ai.runs.retry", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiInvoke | TenantPermissions.ConversationsWrite)]
[MessagePackObject]
public sealed record RetryAgentRunRequest : IOperation<RetryAgentRunResponse>
{
    [Key(0)] public required Guid RunId { get; init; }
    [Key(1)] public required Guid ProfileId { get; init; }

    public void Validate()
    {
        if (RunId == Guid.Empty || ProfileId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A run ID and a profile are required.");
    }
}

/// <summary>The started (or latest) run of the message, or the limit that prevented the retry, which then stored nothing.</summary>
[MessagePackObject]
public sealed record RetryAgentRunResponse
{
    [Key(0)] public required StartAgentRunOutcome Outcome { get; init; }
    [Key(1)] public Guid? RunId { get; init; }
    [Key(2)] public AiLimitExceeded? Limit { get; init; }
}

/// <summary>
/// Requests durable cancellation of one of the actor's runs in a conversation the channel sees; other runs are not found. Instances that
/// are not running are cancelled at once; running executors observe the request at their next write or lease renewal, and the run ends as
/// cancelled when no instance runs. Cancelling a run never depends on a reader's stream.
/// </summary>
[Operation("ai.runs.cancel", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.Integrations)]
// Owning the run authorizes cancellation; the handler checks it.
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record CancelAgentRunRequest : IOperation<CancelAgentRunResponse>
{
    [Key(0)] public required Guid RunId { get; init; }

    public void Validate()
    {
        if (RunId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A run ID is required.");
    }
}

public enum CancelAgentRunOutcome { Requested = 0, Cancelled = 1, AlreadyEnded = 2 }

[MessagePackObject]
public sealed record CancelAgentRunResponse
{
    [Key(0)] public required CancelAgentRunOutcome Outcome { get; init; }
}

/// <summary>
/// Submits the caller's results of client tool calls of one run: for each call the JSON result the model receives, or an error result. The run
/// is resolved from the calls, within the named conversation or run: only calls of the actor's runs started on the caller's connection are
/// found, and the found calls must belong to one run. A request may answer some of a turn's calls; each call gets its own outcome, and a
/// repeated identical result is idempotent.
/// </summary>
[Operation("ai.runs.client_tool_results.submit", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresTenant(TenantPermissions.AiInvoke | TenantPermissions.ConversationsWrite)]
[MessagePackObject]
public sealed record SubmitClientToolResultsRequest : IOperation<SubmitClientToolResultsResponse>
{
    public const int MaximumResults = AiProfileSettings.MaximumToolCallsPerResponse;

    /// <summary>The conversation whose run the calls belong to; exactly one of this and <see cref="RunId"/> is given.</summary>
    [Key(0)] public Guid? ConversationId { get; init; }
    [Key(1)] public Guid? RunId { get; init; }
    [Key(2)] public required IReadOnlyList<AiClientToolResult> Results { get; init; }

    public void Validate()
    {
        if ((ConversationId is null) == (RunId is null) || ConversationId == Guid.Empty || RunId == Guid.Empty || Results is null
            || Results.Count is 0 or > MaximumResults || Results.Any(x => x is null || x.ToolInvocationId == Guid.Empty || x.Result is null)
            || Results.Select(x => x.ToolInvocationId).Distinct().Count() != Results.Count)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"Client tool results name a conversation or a run and 1–{MaximumResults} distinct tool invocations, each with a result.");
    }
}

/// <summary>The caller's result of one client tool call.</summary>
[MessagePackObject]
public sealed record AiClientToolResult
{
    public const int MaximumResultBytes = 64 * 1024;

    [Key(0)] public required Guid ToolInvocationId { get; init; }
    /// <summary>The result as JSON, at most <see cref="MaximumResultBytes"/> bytes of UTF-8.</summary>
    [Key(1)] public required string Result { get; init; }
    [Key(2)] public bool IsError { get; init; }
}

// AlreadyResolved: the same result was accepted before. Conflict: the call was answered with another result. Expired: its deadline passed.
// Cancelled: the run or the waiting agent ended. NotFound: no such call of a run of the caller's connection in the named conversation or run.
// Invalid: not JSON or too large.
public enum SubmitClientToolResultOutcome { Accepted = 0, AlreadyResolved = 1, Conflict = 2, Expired = 3, Cancelled = 4, NotFound = 5, Invalid = 6 }

/// <summary>The run the calls belong to (null when none was found) and one outcome per submitted call, in request order.</summary>
[MessagePackObject]
public sealed record SubmitClientToolResultsResponse
{
    [Key(0)] public Guid? RunId { get; init; }
    [Key(1)] public required IReadOnlyList<AiClientToolResultOutcome> Outcomes { get; init; }
}

[MessagePackObject]
public sealed record AiClientToolResultOutcome
{
    [Key(0)] public required Guid ToolInvocationId { get; init; }
    [Key(1)] public required SubmitClientToolResultOutcome Outcome { get; init; }
}
