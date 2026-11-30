namespace Corfedo.Channel.Api;

// The profile set for API access (Settings › Client access), which answers every message over the API; Default marks it.
public sealed record AiProfile
{
    public required Guid ProfileId { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Model { get; init; }
    public required bool Default { get; init; }
    public required bool Usable { get; init; }
}

public sealed record AiProfileList
{
    public required IReadOnlyList<AiProfile> Profiles { get; init; }
}
