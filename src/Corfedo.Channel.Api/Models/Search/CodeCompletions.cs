namespace Corfedo.Channel.Api;

public sealed record CodeCompletions
{
    public required CodeSearchStatus Status { get; init; }
    public IReadOnlyList<string> Suggestions { get; init; } = [];
    public CodeSearchExecution? Execution { get; init; }
    public bool HasMore { get; init; }
    public bool ScopeReduced { get; init; }
    public bool OutputTruncated { get; init; }
}
