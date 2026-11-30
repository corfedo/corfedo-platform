namespace Corfedo.Channel.Api;

public sealed record IgnoredContextSelection : IgnoredScopeEntry
{
    public Guid? ContextId { get; init; }
    public string? Name { get; init; }
}
