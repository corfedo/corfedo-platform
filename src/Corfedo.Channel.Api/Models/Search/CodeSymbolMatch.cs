namespace Corfedo.Channel.Api;

public sealed record CodeSymbolMatch
{
    public required string Repository { get; init; }
    public required string RepositoryId { get; init; }
    public string? Path { get; init; }
    public required string Revision { get; init; }
    public required CodeReadStatus Status { get; init; }
    public string? Snippet { get; init; }
    public CodeSymbol? Symbol { get; init; }
}
