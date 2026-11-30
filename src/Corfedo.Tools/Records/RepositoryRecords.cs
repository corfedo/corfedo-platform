using System.ComponentModel;

namespace Corfedo.Tools.Records;

// Script records: the structured form of a tool result that scripts receive from tools.call, built from the same Gateway result as the
// text. Repositories appear by canonical name and commits as 12-character revisions; internal IDs never appear. Field names use the
// text's words. Every item a citation can name carries a ref, a token unique within the script that maps to the item's ToolItem. A
// Description becomes the field's comment in the TypeScript declarations.

/// <summary>list_repositories: the repositories on this page, their total and this page's position.</summary>
public sealed record ListRepositoriesResult
{
    public required long Total { get; init; }
    [Description("index of the first repository of this page")]
    public required long Start { get; init; }
    public required IReadOnlyList<RepositoryRecord> Repositories { get; init; }
    public string? Continuation { get; init; }
}

/// <summary>A repository: its canonical name and, when it is indexed, the ref it indexes with its revision and commit date.</summary>
public sealed record RepositoryRecord
{
    public required string Name { get; init; }
    public required bool CodeReadable { get; init; }
    [Description("HEAD, refs/heads/…, refs/tags/… or a commit SHA; absent when not indexed")]
    public string? IndexedRef { get; init; }
    public string? Revision { get; init; }
    public DateTimeOffset? Committed { get; init; }
}
