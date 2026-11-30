namespace Corfedo.Channel.Api;

public sealed record IgnoredRepositorySelection : IgnoredScopeEntry
{
    public required RepositorySelector Selector { get; init; }
    public bool Excluded { get; init; }
}
