namespace Corfedo.Channel.Api;

// Reports a query repo: filter that matched no authorized repository; typed scope does not accept it.
public sealed record RepositoryRegexSelector : RepositorySelector
{
    public required string Pattern { get; init; }
}
