using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Contracts.Execution;

namespace Corfedo.Ai.Execution.Tools;

/// <summary>The result of one tool call as sent to the model, with the failure code it carries and the evidence of its items.</summary>
internal sealed record ToolOutcome
{
    public const string StaleRevision = ToolFailures.StaleRevision;

    public required string Content { get; init; }
    public string? ErrorCode { get; init; }
    public int? ResultCount { get; init; }
    public IReadOnlyList<AgentEvidenceWrite> Evidence { get; init; } = [];

    /// <summary>A typed failure the model can act on: <c>{code, message, retryable}</c>, never exception text.</summary>
    public static ToolOutcome Failure(FailureCode code, string message, bool retryable = false) => Failure(ToolFailure.Of(code, message, retryable));

    /// <summary>
    /// A failure with the serving revision of a stale read or the current version of a stale file write; candidates are already in the message
    /// of a direct call.
    /// </summary>
    public static ToolOutcome Failure(ToolFailure failure) => new()
    {
        Content = ToolResults.Failure(failure.Code, failure.Message, failure.Retryable, failure.CurrentRevision, currentVersion: failure.CurrentVersion),
        ErrorCode = failure.Code
    };
}
