using System.Text.Json;

namespace Corfedo.Channel.Api;

public enum AiRunStatus { Queued, Running, WaitingForClient, CancelRequested, Ended }

public enum AiRunOutcome
{
    Completed, CompletedBudgetLimited, CompletedTruncated, CompletedDeadlineLimited, LimitReached, CostCapReached, StructuredOutputInvalid,
    ContextExhausted, RecoveryExhausted, Failed, Cancelled
}

public enum AiCitationKind { Repository, File, Directory, Finding, Advisory }

// What a citation key of the answer names; line ranges stay in the answer's cite: links. An advisory is public reference data of no
// repository; a finding is numbered within its repository.
public sealed record AiCitation
{
    public required AiCitationKind Kind { get; init; }
    public AiCitedRepository? Repository { get; init; }
    public string? Revision { get; init; }
    public string? Path { get; init; }
    public string? Advisory { get; init; }
    public string? Finding { get; init; }
}

// The repository's name is absent when the caller can no longer read it.
public sealed record AiCitedRepository
{
    public required string Id { get; init; }
    public string? Name { get; init; }
}

// Token counts and model calls of the run. Cost is in currency units: reported for settled calls, estimated for interrupted calls whose
// usage was never reported, and their sum as amount.
public sealed record AiUsage
{
    public required string InputTokens { get; init; }
    public required string OutputTokens { get; init; }
    public required string CachedInputTokens { get; init; }
    public required int ModelCalls { get; init; }
    public required AiCost Cost { get; init; }
}

public sealed record AiCost
{
    public required decimal Amount { get; init; }
    public required string Currency { get; init; }
    public required decimal Reported { get; init; }
    public required decimal Estimated { get; init; }
}

// A client tool call the caller is asked to run; arguments are the model's JSON arguments.
public sealed record AiToolCall
{
    public required Guid CallId { get; init; }
    public required string Name { get; init; }
    public required JsonElement Arguments { get; init; }
    public required DateTimeOffset Deadline { get; init; }
}

// Text the root agent wrote in one step; an uncommitted step's text may still be discarded.
public sealed record AiStepText
{
    public required int Step { get; init; }
    public required string Text { get; init; }
    public required bool Committed { get; init; }
}

// A message or tool-result request without streaming: the run ended (status ended with its outcome, and the answer when the outcome is a
// completed one), waits for the required calls (waitingForClient), or is still working when the request's wait ended, so the caller
// reattaches after sequence. A tool-result request also carries its per-call outcomes.
public sealed record AiRunResult
{
    public required Guid RunId { get; init; }
    public required Guid ConversationId { get; init; }
    public Guid? MessageId { get; init; }
    public required AiRunStatus Status { get; init; }
    public AiRunOutcome? Outcome { get; init; }
    public string? FailureCategory { get; init; }
    public JsonElement? Answer { get; init; }
    public IReadOnlyDictionary<string, AiCitation>? Citations { get; init; }
    public AiUsage? Usage { get; init; }
    public required IReadOnlyList<AiToolCall> RequiredCalls { get; init; }
    public required string Sequence { get; init; }
    public IReadOnlyList<AiToolResultStatus>? Outcomes { get; init; }
}

public enum AiCancelOutcome { Requested, Cancelled, AlreadyEnded }

public sealed record AiRunCancellation
{
    public required AiCancelOutcome Outcome { get; init; }
}
