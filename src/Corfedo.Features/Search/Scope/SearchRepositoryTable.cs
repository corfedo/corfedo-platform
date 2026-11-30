using Corfedo.Contracts.Search;

namespace Corfedo.Features.Search.Scope;

/// <summary>
/// The repositories a search page names, with the parts of their canonical names, whether they are archived, forks or public, and the
/// package versions behind their depends_on: matches, from the read's resolved scope.
/// </summary>
internal static class SearchRepositoryTable
{
    public static IReadOnlyList<CodeSearchRepository> Build(SelectedSearchScope? selection, IEnumerable<long> named)
    {
        if (selection is null) return [];
        var known = selection.View.Included.Concat(selection.Mentioned).DistinctBy(x => x.RepositoryId).ToDictionary(x => x.RepositoryId);
        return named.Concat(selection.Mentioned.Select(x => x.RepositoryId)).Distinct()
            .Select(id => known.GetValueOrDefault(id)).OfType<ResolvedScopeRepository>()
            .Select(x => Row(x, selection.Dependencies.GetValueOrDefault(x.RepositoryId) ?? [])).OrderBy(x => x.Repository, StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyList<CodeSearchRepository> Build(SelectedSearchScope? selection, CodeSearchPage page) => Build(selection,
        page.Results.Select(x => x switch
        {
            CodeFileSearchResult file => file.Source.RepositoryId,
            CodeSymbolSearchResult symbol => symbol.Source.RepositoryId,
            CodeRepositorySearchResult repository => repository.RepositoryId,
            _ => throw new ArgumentOutOfRangeException(nameof(page))
        }).Concat(page.Repositories.Select(x => x.RepositoryId))
            .Concat(page.Scope?.Exclusions.SelectMany(x => x.RepositoryIds) ?? []));

    private static CodeSearchRepository Row(ResolvedScopeRepository repository, IReadOnlyList<CodeSearchRepositoryDependency> dependencies)
    {
        var slash = repository.Name.LastIndexOf('/');
        var canonical = RepositoryScopeResolution.CanonicalName(repository.ForgeOrigin, repository.Name);
        return new() { RepositoryId = repository.RepositoryId, Repository = canonical, Host = canonical[..^(repository.Name.Length + 1)],
            Provider = repository.Provider, Owner = slash > 0 ? repository.Name[..slash] : "", Name = repository.Name[(slash + 1)..],
            Archived = repository.Archived, Fork = repository.Fork, Public = repository.Public, Dependencies = dependencies };
    }
}
