namespace Corfedo.Channel.Api;

// A saved context the scope used: the caller's own of that name, else the workspace's.
public sealed record ResolvedScopeContext
{
    public required Guid ContextId { get; init; }
    public required string Name { get; init; }
    public required ContextOwner Owner { get; init; }
}
