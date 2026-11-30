namespace Corfedo.Channel.Api;

public sealed record ContextNameSuggestion : ScopeNameSuggestion
{
    public required Guid ContextId { get; init; }
    public required ContextOwner Owner { get; init; }
}
