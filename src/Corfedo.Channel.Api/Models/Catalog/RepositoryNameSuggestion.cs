namespace Corfedo.Channel.Api;

public sealed record RepositoryNameSuggestion : ScopeNameSuggestion
{
    public required string RepositoryId { get; init; }
    public required string Provider { get; init; }
    public required string ForgeHost { get; init; }
}
