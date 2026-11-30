namespace Corfedo.Channel.Api;

public sealed record SearchCode
{
    public required string Query { get; init; }
    public SearchScope? Scope { get; init; }
    public SearchCodeOptions Options { get; init; } = new();
    public string? Continuation { get; init; }
}
