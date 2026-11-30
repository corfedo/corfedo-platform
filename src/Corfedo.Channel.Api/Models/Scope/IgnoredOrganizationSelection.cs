namespace Corfedo.Channel.Api;

public sealed record IgnoredOrganizationSelection : IgnoredScopeEntry
{
    public required string Namespace { get; init; }
    public bool Excluded { get; init; }
}
