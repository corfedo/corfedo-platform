namespace Corfedo.Channel.Api;

public sealed record CompleteCode
{
    public required CodeCompletionField Field { get; init; }
    public required string Prefix { get; init; }
    public bool CaseSensitive { get; init; } = true;
    public SearchScope? Scope { get; init; }
    public int? Limit { get; init; }
    public int? DeadlineMilliseconds { get; init; }
    public string? MaximumWorkUnits { get; init; }
}
