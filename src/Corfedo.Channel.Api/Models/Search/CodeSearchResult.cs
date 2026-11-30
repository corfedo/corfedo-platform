using System.Text.Json.Serialization;
namespace Corfedo.Channel.Api;
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(CodeFileSearchResult), "file")]
[JsonDerivedType(typeof(CodeRepositorySearchResult), "repository")]
[JsonDerivedType(typeof(CodeSymbolSearchResult), "symbol")]
public abstract record CodeSearchResult;
public sealed record CodeFileSearchResult : CodeSearchResult
{
    public required string Repository { get; init; }
    public required string RepositoryId { get; init; }
    public required string Path { get; init; }
    public required string Revision { get; init; }
    // Absent when no occurrence of the terms was found in the file, for a hit through its path or a declared name.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodeContentMatch? ContentMatch { get; init; }
}
public sealed record CodeRepositorySearchResult : CodeSearchResult
{
    public required string Repository { get; init; }
    public required string RepositoryId { get; init; }
}
// A symbol declaration returned for type:symbol.
public sealed record CodeSymbolSearchResult : CodeSearchResult
{
    public required string Repository { get; init; }
    public required string RepositoryId { get; init; }
    public string? Path { get; init; }
    public required string Revision { get; init; }
    public required CodeReadStatus Status { get; init; }
    public string? Snippet { get; init; }
    public CodeSymbol? Symbol { get; init; }
}
public sealed record CodeContentMatch
{
    public IReadOnlyList<CodeByteRange> Ranges { get; init; } = [];
    public bool RangesTruncated { get; init; }
    public IReadOnlyList<CodeSourceChunk> Chunks { get; init; } = [];
    public bool ChunksTruncated { get; init; }
}
