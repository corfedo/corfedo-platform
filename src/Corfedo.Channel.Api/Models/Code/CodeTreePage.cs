namespace Corfedo.Channel.Api;

public sealed record CodeTreePage
{
    public required CodeReadStatus Status { get; init; }
    public required string Repository { get; init; }
    public string? Revision { get; init; }
    public string? CurrentRevision { get; init; }
    public IReadOnlyList<CodeTreeEntry> Entries { get; init; } = [];
    public CodeSearchExecution? Execution { get; init; }
    public string? Continuation { get; init; }
}
