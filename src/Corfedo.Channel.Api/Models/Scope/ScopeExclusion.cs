namespace Corfedo.Channel.Api;

public sealed record ScopeExclusion
{
    public required string Qualifier { get; init; }
    public required string Value { get; init; }
    public bool Negated { get; init; }
    public required ScopeExclusionReason Reason { get; init; }
    public required int Repositories { get; init; }
}
