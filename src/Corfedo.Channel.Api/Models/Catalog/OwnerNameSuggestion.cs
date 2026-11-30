namespace Corfedo.Channel.Api;

/// <summary>A repository namespace, which <c>org:</c> matches, with the number of accessible repositories in it.</summary>
public sealed record OwnerNameSuggestion : ScopeNameSuggestion
{
    public required int RepositoryCount { get; init; }
}
