namespace Corfedo.Channel.Api;

public sealed record CodeSearchCoverage
{
    public required string RepositoryId { get; init; }
    // The canonical name.
    public required string Repository { get; init; }
    public required SearchCoverageState State { get; init; }
    public SearchCoverageFailure Failure { get; init; }
    public IReadOnlyList<SearchPartialReason> PartialReasons { get; init; } = [];
}
