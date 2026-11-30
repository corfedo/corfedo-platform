namespace Corfedo.Data.Entities.Catalog;

public enum SearchHistoryCaseMode { No, Yes }
public enum SearchHistoryResultType { File = 1, Path, Repository, Symbol }

public sealed class SearchHistoryEntry
{
    public Guid EntryId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public string Query { get; set; } = "";
    public SearchHistoryCaseMode CaseMode { get; set; }
    public SearchHistoryResultType ResultType { get; set; } = SearchHistoryResultType.File;
    public SearchHistoryScope Scope { get; set; } = new();
    public DateTimeOffset LastSubmittedAt { get; set; }
    public byte[] CanonicalHash { get; set; } = [];
}

// Historical selection inputs are identities, never cached display names or grants. Deleted repositories/contexts remain unavailable history chips.
public sealed class SearchHistoryScope
{
    public long[]? RepositoryIds { get; set; }
    public Guid[]? ContextIds { get; set; }
    public long[] ExcludedRepositoryIds { get; set; } = [];
    public long? DirectoryRepositoryId { get; set; }
    public string? DirectoryPrefix { get; set; }
}
