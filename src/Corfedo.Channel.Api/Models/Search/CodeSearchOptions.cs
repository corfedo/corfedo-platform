namespace Corfedo.Channel.Api;

public sealed record CodeSearchOptions
{
    public CodeResultType? ResultType { get; init; }
    public int? MaxRangesPerHit { get; init; }
    public int? PageSize { get; init; }
    public int? SnippetBytes { get; init; }
    public int? MaximumFileBytes { get; init; }
    public int? DeadlineMilliseconds { get; init; }
    public string? MaximumWorkUnits { get; init; }
}
