using System.ComponentModel.DataAnnotations.Schema;

namespace Corfedo.Data.Entities.Ai;

public enum AgentRunOutcome
{
    Completed = 0, CompletedBudgetLimited = 1, CompletedTruncated = 2, CompletedDeadlineLimited = 3, LimitReached = 4, CostCapReached = 5,
    StructuredOutputInvalid = 6, ContextExhausted = 7, RecoveryExhausted = 8, Failed = 9, Cancelled = 10
}

// The channel a run's request chain started on; values follow the invocation channels.
public enum AgentRunOrigin { Browser = 1, Api = 2, Mcp = 3, Ai = 4, Integration = 6 }

/// <summary>
/// One run: the coordination boundary of a conversation turn. It holds the authority, composition inputs, budgets and their counters,
/// cancellation, deadline, journal sequence and final outcome. Running and waiting are derived from its instances.
/// </summary>
public sealed class AgentRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid MessageId { get; set; }
    public Guid EffectiveActorId { get; set; }
    public Guid ProfileId { get; set; }
    public int ProfileVersion { get; set; }
    public Guid ProviderConnectionId { get; set; }
    public string Model { get; set; } = "";
    // The profile's subagent model when the run offers delegate; null when subagents use the main model or cannot run.
    public string? SubagentModel { get; set; }
    public AgentRunAuthority Authority { get; set; } = new();

    public AgentRunOrigin Origin { get; set; }
    // The originating browser session, client connection or integration installation; never a secret.
    public Guid? CredentialReference { get; set; }
    // The credential's revision when the channel's revocation cancels runs; a revocation fence at or above it cancels the run.
    public long? CredentialRevision { get; set; }
    // The originating connection; client tool results are accepted only from it.
    public Guid ContinuityId { get; set; }
    public Guid CorrelationId { get; set; }
    public string? UserAgent { get; set; }
    public string? ClientName { get; set; }
    public string? ClientVersion { get; set; }
    public string? NetworkAddress { get; set; }

    public int ModelCallBudget { get; set; }
    public int ToolCallsPerResponse { get; set; }
    public int ScriptCallsPerRun { get; set; }
    public int OutputTokensPerCall { get; set; }
    public int MaximumDepth { get; set; }
    public int MaximumFanOut { get; set; }
    public int ContextThresholdPercent { get; set; }
    public DateTimeOffset Deadline { get; set; }
    public decimal? CostCap { get; set; }

    public int ModelCallsAdmitted { get; set; }
    // Script calls reserved by the run's scripts: those made, and the unused allowance of scripts still running or interrupted.
    public int ScriptCallsUsed { get; set; }
    public int FinalCallsReserved { get; set; }
    public decimal CostCommitted { get; set; }
    public decimal CostReserved { get; set; }
    public long LastEventSequence { get; set; }
    // Cursors below this sequence receive a reset: earlier events may have been purged.
    public long ReplayFloor { get; set; }
    public long StateRevision { get; set; } = 1;

    public DateTimeOffset? CancellationRequestedAt { get; set; }
    // The actor whose request cancelled the run; null when the platform requested it, as a credential revocation does.
    public Guid? CancellationRequestedBy { get; set; }
    public AgentRunOutcome? Outcome { get; set; }
    public string? FailureCategory { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>
/// The authority a run stores at start: the starting invocation's delegated permissions intersected with the profile's tool permissions,
/// and its repository selection with saved contexts resolved to repositories.
/// </summary>
public sealed class AgentRunAuthority
{
    public long RepositoryPermissions { get; set; }
    public long TenantPermissions { get; set; }
    public bool AllRepositories { get; set; }
    public long[] RepositoryIds { get; set; } = [];
}

public enum AgentInstanceMode { Fresh = 0, Fork = 1 }
public enum AgentInstanceState { Runnable = 0, Running = 1, Awaiting = 2, Completed = 3, Failed = 4, Cancelled = 5, TimedOut = 6 }

/// <summary>
/// The root agent or one subagent of a run: the execution boundary that holds the lease. The lease columns belong to the Corfedo Work
/// source <see cref="AgentInstanceLeases"/> and are mapped as shadow properties.
/// </summary>
public sealed class AgentInstance
{
    public Guid AgentInstanceId { get; set; }
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    // The delegate invocation that created this subagent; null for the root agent.
    public Guid? ParentInvocationId { get; set; }
    public Guid? ParentInstanceId { get; set; }
    public int Depth { get; set; }
    public AgentInstanceMode Mode { get; set; }
    public AgentComposition Composition { get; set; }
    public AgentInstanceState State { get; set; }
    public string Model { get; set; } = "";
    public DateTimeOffset Deadline { get; set; }
    public int ConsecutiveRecoveries { get; set; }
    // Whether the instance still holds its reserved final call.
    public bool FinalCallReserved { get; set; }
    public string? FailureCategory { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public enum AgentAttemptOutcome { Completed = 0, Awaiting = 1, Failed = 2, Cancelled = 3, Interrupted = 4 }

/// <summary>One claim of one agent instance: its execution version is the claim's lease epoch, its executor the claiming process's Work owner.</summary>
public sealed class AgentInstanceAttempt
{
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public Guid AgentInstanceId { get; set; }
    public int AttemptNumber { get; set; }
    public long ExecutionVersion { get; set; }
    public Guid ExecutorId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public AgentAttemptOutcome? Outcome { get; set; }
    public string? FailureCategory { get; set; }
    public int ToolCallCount { get; set; }
}

public enum ModelCallKind { Normal = 0, Final = 1, Repair = 2 }
public enum ModelCallState { Admitted = 0, Settled = 1, Interrupted = 2 }
public enum CostSource { Reported = 0, Priced = 1 }

/// <summary>
/// The durable identity of one admitted model call. Its usage and cost are settled exactly once; token counts the provider did not report
/// stay null (unknown).
/// </summary>
public sealed class ModelCall
{
    public Guid CallId { get; set; }
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public Guid AgentInstanceId { get; set; }
    public int AttemptNumber { get; set; }
    public long ExecutionVersion { get; set; }
    // The step the call was admitted for; a step repeated after an interruption admits a new call with the same number.
    public int StepNumber { get; set; }
    public ModelCallKind Kind { get; set; }
    public ModelCallState State { get; set; }
    public Guid ProviderConnectionId { get; set; }
    public string Model { get; set; } = "";
    public decimal CostEstimate { get; set; }
    public decimal? Cost { get; set; }
    public CostSource? CostSource { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CacheReadTokens { get; set; }
    public long? CacheWriteTokens { get; set; }
    public long? ReasoningTokens { get; set; }
    public DateTimeOffset AdmittedAt { get; set; }
    public DateTimeOffset? SettledAt { get; set; }
}

public enum ToolInvocationKind { Core = 0, Delegate = 1, Client = 2 }
public enum ToolInvocationState { Started = 0, Completed = 1, Failed = 2 }

/// <summary>The identity of one tool call; a read-only call repeated after a crash keeps it.</summary>
public sealed class ToolInvocation
{
    public Guid ToolInvocationId { get; set; }
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public Guid AgentInstanceId { get; set; }
    // The delegate invocation of the subagent that made this call; null for the root agent's calls.
    public Guid? ParentInvocationId { get; set; }
    public int StepNumber { get; set; }
    public int Ordinal { get; set; }
    public string Name { get; set; } = "";
    public ToolInvocationKind Kind { get; set; }
    public ToolInvocationState State { get; set; }
    public string? ErrorCode { get; set; }
    public int? ResultCount { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public enum AgentWaitState { Open = 0, Resolved = 1 }
public enum AgentWaitOutcome { Result = 0, Failed = 1, TimedOut = 2, Cancelled = 3 }

/// <summary>An open wait of one pending invocation; it resolves exactly once.</summary>
public abstract class AgentWait
{
    public Guid WaitId { get; set; }
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public Guid AgentInstanceId { get; set; }
    public Guid ToolInvocationId { get; set; }
    public AgentWaitState State { get; set; }
    public AgentWaitOutcome? Outcome { get; set; }
    public DateTimeOffset Deadline { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}

/// <summary>A delegate invocation waiting for its child instance.</summary>
public sealed class SubagentWait : AgentWait
{
    public Guid ChildInstanceId { get; set; }
}

/// <summary>A client tool invocation waiting for the caller's result, stored as client-provided.</summary>
public sealed class ClientToolWait : AgentWait
{
    public string? Result { get; set; }
    public byte[]? ResultHash { get; set; }
}

// The values are those of the matching context reference kinds.
public enum EvidenceKind { Repository = 0, Source = 1, Directory = 3, Finding = 8, Advisory = 9 }

/// <summary>
/// A thing tool results returned in a conversation: a repository, a file at a revision, a directory at a revision, a public advisory by its
/// ID or a repository's security finding by its number. Its citation key is <c>c</c> followed by its conversation-scoped ordinal; the same
/// thing keeps its key in every call and run of the conversation.
/// </summary>
public sealed class ConversationEvidence
{
    public Guid TenantId { get; set; }
    public Guid ConversationId { get; set; }
    public int Ordinal { get; set; }
    public EvidenceKind Kind { get; set; }
    // Null for an advisory, which is public reference data of no repository.
    public long? RepositoryId { get; set; }
    // Null for a repository; a directory's path is relative to the repository root, empty for the root.
    public string? Revision { get; set; }
    public string? Path { get; set; }
    // The advisory's display ID, for an advisory only.
    public string? Advisory { get; set; }
    // The finding number within its repository, for a finding only.
    public long? FindingId { get; set; }
    // Lines in the file at this revision, known once a read returned it.
    public int? LineCount { get; set; }
}

/// <summary>
/// The return of an evidence item by one tool call: its rank in the result and the line ranges the result showed (search excerpts, a
/// symbol's lines or the lines read). The lines explain the result; they are not part of the evidence's identity.
/// </summary>
public sealed class EvidenceOccurrence
{
    public Guid TenantId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid RunId { get; set; }
    public Guid ToolInvocationId { get; set; }
    public int Ordinal { get; set; }
    public int Rank { get; set; }
    public List<EvidenceLines> Lines { get; set; } = [];
}

/// <summary>One-based inclusive lines of a file.</summary>
[ComplexType]
public sealed class EvidenceLines
{
    public int Start { get; set; }
    public int End { get; set; }
}

/// <summary>
/// A citation of an evidence item in a run's answer; <see cref="Number"/> orders the run's distinct citation targets. The optional lines
/// point to a place in the cited file and do not narrow what is cited.
/// </summary>
public sealed class EvidenceCitation
{
    public Guid TenantId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid RunId { get; set; }
    public int Number { get; set; }
    public int Ordinal { get; set; }
    public int? StartLine { get; set; }
    public int? EndLine { get; set; }
}
