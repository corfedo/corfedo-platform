using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Repositories;

[MessagePackObject]
public sealed record RepositoryIndexSettings
{
    [Key(1)] public IReadOnlyList<string> ExcludeOverrides { get; init; } = [];
    [Key(2)] public IReadOnlyList<string> IncludeOverrides { get; init; } = [];
    [Key(3)] public int MaxFileBytes { get; init; } = 8 * 1024 * 1024;
    [Key(4)] public int MaxPartitionBytes { get; init; } = 8 * 1024 * 1024;
    [Key(5)] public int IdentifierBudgetPerModule { get; init; } = 4096;
    [Key(6)] public int ImportBudgetPerModule { get; init; } = 4096;
    [Key(7)] public bool DependenciesEnabled { get; init; } = true;
    [Key(9)] public bool IncludeDependencyFiles { get; init; } = true;

    public RepositoryIndexSettings Canonicalize()
    {
        if (MaxFileBytes is < 1 or > 8 * 1024 * 1024 || MaxPartitionBytes < MaxFileBytes || MaxPartitionBytes > 8 * 1024 * 1024
            || IdentifierBudgetPerModule is < 0 or > 65536 || ImportBudgetPerModule is < 0 or > 65536)
            throw new OperationFailure(FailureCode.InvalidArgument, "Indexing resource limits are outside the supported range.");
        return this with { ExcludeOverrides = Patterns(ExcludeOverrides), IncludeOverrides = Patterns(IncludeOverrides) };
    }

    private static IReadOnlyList<string> Patterns(IReadOnlyList<string> values)
    {
        if (values is null || values.Count > 64 || values.Any(value => string.IsNullOrEmpty(value) || value.Length > 256
            || value.StartsWith('/') || value.Split('/').Any(part => part is ".." or ".")
            || value.Any(character => !char.IsAsciiLetterOrDigit(character) && !"/._-@*?".Contains(character, StringComparison.Ordinal))))
            throw new OperationFailure(FailureCode.InvalidArgument, "Use at most 64 relative glob patterns of at most 256 characters; only *, ** and ? wildcards are supported.");
        return Array.AsReadOnly(values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    public static void ValidateRef(string value)
    {
        var exact = value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);
        var named = value is { Length: > 10 and <= 1024 }
            && (value.StartsWith("refs/heads/", StringComparison.Ordinal) || value.StartsWith("refs/tags/", StringComparison.Ordinal))
            && !value.EndsWith('/') && !value.EndsWith('.') && !value.Contains("..", StringComparison.Ordinal)
            && !value.Contains("//", StringComparison.Ordinal) && !value.Contains("@{", StringComparison.Ordinal)
            && !value.Split('/').Any(part => part.StartsWith('.') || part.EndsWith(".lock", StringComparison.Ordinal))
            && value.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c) && !"~^:?*[\\".Contains(c, StringComparison.Ordinal));
        if (value != "HEAD" && !exact && !named)
            throw new OperationFailure(FailureCode.InvalidArgument, "Select HEAD, a full refs/heads or refs/tags name, or an exact Git object ID.");
    }
}
