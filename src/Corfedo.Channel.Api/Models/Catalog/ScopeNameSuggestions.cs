namespace Corfedo.Channel.Api;

public sealed record ScopeNameSuggestions
{
    public IReadOnlyList<ScopeNameSuggestion> Matches { get; init; } = [];
}
