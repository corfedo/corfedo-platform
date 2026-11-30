using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Tools;

namespace Corfedo.Ai.Runs.Tools;

/// <summary>
/// A failed tool call as the model receives it, from a direct call or a script: a code, a message, whether to retry, and for typed outcomes
/// the serving revision to read instead or the repository names the run may mean.
/// </summary>
internal sealed record ToolFailure
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public bool Retryable { get; init; }
    public string? CurrentRevision { get; init; }
    // The current version of a conversation file a write was not based on.
    public int? CurrentVersion { get; init; }
    public IReadOnlyList<string>? Candidates { get; init; }

    public static ToolFailure Of(string code, string message, bool retryable = false) => new() { Code = code, Message = message, Retryable = retryable };

    public static ToolFailure Of(FailureCode code, string message, bool retryable = false) => Of(code.PublicName(), message, retryable);
}

/// <summary>The failures of catalog tool calls. Direct calls and script calls map them alike.</summary>
internal static class ToolFailures
{
    public const string StaleRevision = "stale_revision";

    // Messages of argument and request failures help the model correct the call, and a capacity failure says which limit refused; access
    // and availability failures use fixed messages, so a result never tells a missing resource from one the run may not read.
    public static ToolFailure Of(OperationFailure failure) => failure.Code switch
    {
        FailureCode.InvalidArgument or FailureCode.ContinuationExpired or FailureCode.AmbiguousRepository or FailureCode.Conflict
            or FailureCode.RevisionChanged or FailureCode.AlreadyExists =>
            ToolFailure.Of(failure.Code, failure.Message),
        FailureCode.NotFound or FailureCode.RepositoryNotFound or FailureCode.ConversationDeleted or FailureCode.PermissionDenied
            or FailureCode.Unauthenticated =>
            ToolFailure.Of(FailureCode.NotFound, "Nothing exists here that this run may read."),
        FailureCode.ResourceExhausted => ToolFailure.Of(failure.Code, failure.Message, retryable: true),
        FailureCode.Unavailable => ToolFailure.Of(failure.Code, "The search service is unavailable.", retryable: true),
        FailureCode.DeadlineExceeded => ToolFailure.Of(failure.Code, "The search took too long; narrow it and try again.", retryable: true),
        _ => ToolFailure.Of(FailureCode.Internal, "The tool failed.")
    };

    // A read that found nothing to return: a typed result the model can act on.
    public static ToolFailure Of(ToolUnread unread) => unread.Status switch
    {
        CodeReadStatus.Stale => ToolFailure.Of(StaleRevision, "This revision is no longer served; read the current revision instead.") with
        {
            CurrentRevision = unread.CurrentRevision
        },
        CodeReadStatus.NotFound => ToolFailure.Of(FailureCode.NotFound, "Nothing exists at this path and revision."),
        _ => ToolFailure.Of(FailureCode.Unavailable, "The repository's index is not available at the moment.", retryable: true)
    };

    // A name that matches no repository of the run or several. Candidates are names the run can read, so a result never tells a missing
    // repository from one the run may not read.
    public static ToolFailure Of(ToolUnresolved unresolved)
    {
        var (name, names) = (unresolved.Name, string.Join(", ", unresolved.Candidates));
        if (unresolved.Ambiguous)
            return ToolFailure.Of(FailureCode.AmbiguousRepository,
                name is null ? $"Several repositories have a requested name; use one of: {names}." : $"Several repositories are named {name}; use one of: {names}.")
                with { Candidates = unresolved.Candidates };
        var named = name is null ? "No repository of this run has a requested name." : $"No repository of this run is named {name}.";
        return ToolFailure.Of(FailureCode.NotFound,
            unresolved.Candidates.Count == 0 ? $"{named} Use list_repositories to find its name." : $"{named} Similar names: {names}.")
            with { Candidates = unresolved.Candidates };
    }
}
