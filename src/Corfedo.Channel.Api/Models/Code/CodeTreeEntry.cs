namespace Corfedo.Channel.Api;

public sealed record CodeTreeEntry
{
    public required string Path { get; init; }
    public required bool Directory { get; init; }
    public string SizeBytes { get; init; } = "0";
}
