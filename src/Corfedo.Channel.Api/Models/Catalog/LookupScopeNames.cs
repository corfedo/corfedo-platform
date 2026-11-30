namespace Corfedo.Channel.Api;

public sealed record LookupScopeNames
{
    public string Prefix { get; init; } = "";
    public ScopeNameTarget Target { get; init; }
    public int Limit { get; init; } = 20;
}
