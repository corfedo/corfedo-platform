using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Intelligence.Dependencies;

/// <summary>
/// The contexts of one file in ordinal order. A context that refines another resolves over that context's graph, so a path in
/// a context also holds in every context that refines it, and a name list leaves out a refining context next to the context it
/// refines.
/// </summary>
internal sealed class FileContexts
{
    public static readonly FileContexts None = new([]);

    private readonly Dictionary<int, int> _index;

    public FileContexts(IEnumerable<DependencyContext> contexts)
    {
        All = [.. contexts.OrderBy(x => x.ContextOrdinal)];
        _index = All.Select((x, i) => (x.ContextOrdinal, i)).ToDictionary(x => x.ContextOrdinal, x => x.i);
    }

    public IReadOnlyList<DependencyContext> All { get; }

    /// <summary>The position of a context ordinal in <see cref="All"/>.</summary>
    public int Index(int ordinal) => _index[ordinal];

    public string Name(int ordinal) => All[_index[ordinal]].Name;

    /// <summary>The positions of the context and of the contexts that refine it.</summary>
    public IEnumerable<int> WithRefining(int ordinal) =>
        All.Select((x, i) => (x, i)).Where(x => x.x.ContextOrdinal == ordinal || x.x.RefinesContextOrdinal == ordinal).Select(x => x.i);

    /// <summary>The names of the contexts at the positions, in ordinal order, without a context whose refined context is listed.</summary>
    public IReadOnlyList<string> Names(IEnumerable<int> positions)
    {
        var set = positions.ToHashSet();
        return [.. set.Order().Where(i => All[i].RefinesContextOrdinal is not { } parent || !set.Contains(_index[parent])).Select(i => All[i].Name)];
    }

    /// <summary>The names of the contexts by ordinal; empty when they and the contexts refining them are every context of the file.</summary>
    public IReadOnlyList<string> Limited(IEnumerable<int> ordinals)
    {
        int[] listed = [.. ordinals];
        return listed.SelectMany(WithRefining).Distinct().Count() < All.Count ? Names(listed.Select(Index)) : [];
    }

    /// <summary>The contexts of the build's files, those of the given files without an argument being all.</summary>
    public static async Task<Dictionary<int, FileContexts>> LoadAsync(CorfedoDbContext db, Guid build, IReadOnlyCollection<int>? files,
        CancellationToken cancellationToken)
    {
        var query = db.DependencyContexts.AsNoTracking().Where(x => x.BuildId == build);
        if (files is not null) query = query.Where(x => files.Contains(x.FileOrdinal));
        return (await query.ToArrayAsync(cancellationToken)).GroupBy(x => x.FileOrdinal).ToDictionary(x => x.Key, x => new FileContexts(x));
    }

    /// <summary>The contexts of the files with the given (build, file ordinal) keys, across builds; files without contexts are absent.</summary>
    public static async Task<Dictionary<(Guid Build, int File), FileContexts>> LoadAsync(CorfedoDbContext db, IEnumerable<(Guid Build, int File)> files,
        CancellationToken cancellationToken)
    {
        (Guid Build, int File)[] distinct = [.. files.Distinct()];
        if (distinct.Length == 0) return [];
        Guid[] builds = [.. distinct.Select(x => x.Build)];
        int[] ordinals = [.. distinct.Select(x => x.File)];
        var contexts = await db.DependencyContexts.FromSql($"""
            SELECT c.* FROM unnest({builds}, {ordinals}) AS k("BuildId", "FileOrdinal")
            JOIN intelligence.dependency_contexts c ON c."BuildId" = k."BuildId" AND c."FileOrdinal" = k."FileOrdinal"
            """).AsNoTracking().ToArrayAsync(cancellationToken);
        return contexts.GroupBy(x => (x.BuildId, x.FileOrdinal)).ToDictionary(x => x.Key, x => new FileContexts(x));
    }
}
