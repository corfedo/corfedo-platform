using Corfedo.Contracts.Search;

namespace Corfedo.Tools;

/// <summary>The result of a tool call: its text and items, a read that found nothing to return, or a repository name that did not resolve.</summary>
public abstract record ToolResult;

/// <summary>
/// A successful call: its items in rank order, its text given each item's citation key, or no keys, and its script record given each
/// item's ref. Items naming the same thing receive the same key. The record is the tool's record type of <see cref="ToolDefinition.Record"/>.
/// </summary>
public sealed record ToolOutput : ToolResult
{
    public required IReadOnlyList<ToolItem> Items { get; init; }
    public required int ResultCount { get; init; }
    public required Func<IReadOnlyList<string>?, string> Render { get; init; }
    public required Func<IReadOnlyList<string>, object> Record { get; init; }
}

/// <summary>
/// A read of a file or directory that found nothing to return: not found, unavailable, or a revision no longer served, with the short serving
/// revision to read instead.
/// </summary>
public sealed record ToolUnread : ToolResult
{
    public required CodeReadStatus Status { get; init; }
    public string? CurrentRevision { get; init; }
}

/// <summary>
/// A requested repository name that matched no readable repository or several, with readable candidate names. Name is null when a search
/// named several repositories.
/// </summary>
public sealed record ToolUnresolved : ToolResult
{
    public required bool Ambiguous { get; init; }
    public string? Name { get; init; }
    public IReadOnlyList<string> Candidates { get; init; } = [];
}

public enum ToolItemKind { Repository, Source, Directory, Advisory, Finding }

/// <summary>
/// One returned item: the thing it names (a repository, a file at a revision, a directory at a revision, a public advisory by its ID or a
/// repository's finding by its number) and the lines the result shows of it (search excerpts, a symbol's lines or the lines read). A read
/// also knows the file's line count.
/// </summary>
public sealed record ToolItem
{
    public required ToolItemKind Kind { get; init; }
    // Null for an advisory, which belongs to no repository.
    public long? RepositoryId { get; init; }
    // The canonical name the result shows.
    public string? Repository { get; init; }
    public string? Revision { get; init; }
    public string? Path { get; init; }
    public string? Advisory { get; init; }
    public long? FindingId { get; init; }
    public int? LineCount { get; init; }
    public IReadOnlyList<ToolLines> Lines { get; init; } = [];
}

/// <summary>One-based inclusive lines.</summary>
public sealed record ToolLines
{
    public required int Start { get; init; }
    public required int End { get; init; }
}
