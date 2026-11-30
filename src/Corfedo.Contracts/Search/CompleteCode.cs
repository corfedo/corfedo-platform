using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Search;

public enum CodeCompletionField { Filename, Path, Symbol }

[Operation("search.completions.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresRepositories(RepositoryPermissions.CodeRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record CompleteCodeRequest : IOperation<CompleteCodeResponse>
{
    [Key(0)] public required CodeCompletionField Field { get; init; }
    // Literal prefix, 1–120 UTF-8 bytes. Matching uses the engine's Unicode regex case policy.
    [Key(1)] public required string Prefix { get; init; }
    [Key(2)] public bool CaseSensitive { get; init; } = true;
    [Key(3)] public SearchScope? Scope { get; init; }
    // At most this many ranked candidates are examined for distinct suggestions; default 20, ceiling 1000.
    [Key(4)] public int? Limit { get; init; }
    [Key(5)] public int? DeadlineMilliseconds { get; init; }
    [Key(6)] public ulong? MaximumWorkUnits { get; init; }
}

[MessagePackObject]
public sealed record CompleteCodeResponse
{
    [Key(0)] public required CodeSearchStatus Status { get; init; }
    [Key(1)] public IReadOnlyList<string> Suggestions { get; init; } = [];
    [Key(2)] public CodeSearchExecution? Execution { get; init; }
    [Key(3)] public bool HasMore { get; init; }
    [Key(4)] public bool ScopeReduced { get; init; }
    [Key(5)] public bool OutputTruncated { get; init; }
    // Full paths of the matching files for the Filename and Path fields, distinct and ordered; empty for Symbol.
    [Key(6)] public IReadOnlyList<string> Paths { get; init; } = [];
}
