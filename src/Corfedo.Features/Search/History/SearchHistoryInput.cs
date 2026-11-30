using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;

namespace Corfedo.Features.Search.History;

public sealed record SearchHistoryInput
{
    public required string Query { get; init; }
    public CodeCaseMode CaseMode { get; init; }
    public CodeResultType ResultType { get; init; } = CodeResultType.File;
    public SearchHistorySelection Scope { get; init; } = new();
    public void Validate(bool recording = true)
    {
        if (Query is null || Query.Length > CodeReadLimits.MaximumQueryTextLength
            || Scope is null || Scope.ExcludedRepositoryIds is null || Scope.Directory is { Prefix: null })
            throw new OperationFailure(FailureCode.InvalidArgument, "History requires bounded query text and typed scope.");
        if (Scope.RepositoryIds?.Count > CodeReadLimits.MaximumRepositories || Scope.ExcludedRepositoryIds.Count > CodeReadLimits.MaximumRepositories
            || Scope.ContextIds?.Count > 32
            || (Scope.Directory is { } directory && directory.Prefix.Length > 4096))
        {
            throw new OperationFailure(FailureCode.InvalidArgument,
                "History scope requires bounded repository/context IDs and a bounded directory prefix.");
        }
        // Failed searches still emit bounded activity; only successful history recording requires valid query intent.
        if (recording && (string.IsNullOrWhiteSpace(Query) || !Enum.IsDefined(CaseMode) || !Enum.IsDefined(ResultType)
            || Scope.RepositoryIds?.Any(x => x <= 0) == true || Scope.ExcludedRepositoryIds.Any(x => x <= 0)
            || Scope.ContextIds?.Any(x => x == Guid.Empty) == true
            || Scope.Directory is { } selected && (selected.RepositoryId <= 0 || selected.Prefix.Length == 0)))
            throw new OperationFailure(FailureCode.InvalidArgument, "History requires valid query options and positive scope identities.");
    }
}
