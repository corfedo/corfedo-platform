namespace Corfedo.Contracts.Search;

public static class CodeReadLimits
{
    public const int MaximumRepositories = 10000;
    public const int MaximumPageSize = 1000;
    public const int MaximumDeadlineMilliseconds = 60000;
    public const int MaximumSnippetBytes = 16384;
    public const int MaximumCursorBytes = 4096;
    public const int MaximumEngineMessageBytes = 4 * 1024 * 1024;
    public const int MaximumHitBytes = 2 * 1024 * 1024;
    public const int MaximumContentBytes = 1024 * 1024;
    public const int MaximumFileBytes = 32 * 1024 * 1024;
    public const int MaximumQueryTextLength = 16384;
    public const int MaximumQueryNodes = 1024;
    public const int MaximumQueryDepth = 16;
    public const int MaximumOperandLength = 4096;
    public const int MaximumQueryCharacters = 65536;
}
