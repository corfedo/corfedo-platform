namespace Corfedo.Channel.Api;

public sealed record CodeSymbolPage
{
    public required CodeReadStatus Status { get; init; }
    public required string Repository { get; init; }
    public required string Path { get; init; }
    public string? Revision { get; init; }
    public string? CurrentRevision { get; init; }
    public IReadOnlyList<CodeSymbol> Symbols { get; init; } = [];
    public CodeSearchExecution? Execution { get; init; }
    public string? Continuation { get; init; }
}
