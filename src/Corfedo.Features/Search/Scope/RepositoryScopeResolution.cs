using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories.Names;

namespace Corfedo.Features.Search.Scope;

public sealed record AuthorizedRepositoryName
{
    public required long RepositoryId { get; init; }
    public required string Provider { get; init; }
    public required string ForgeOrigin { get; init; }
    public required string Name { get; init; }
    public required bool IndexingEnabled { get; init; }
    public bool Archived { get; init; }
    public bool Fork { get; init; }
    public RepositoryVisibility Visibility { get; init; }
    // Gone from its forge: names and default scopes leave it out; its ID still addresses it.
    public bool Gone { get; init; }
    // The forge host with port and path prefix, "/", and the current name, for example github.com/corfedo/corfedo-search.
    public string CanonicalName => RepositoryScopeResolution.CanonicalName(ForgeOrigin, Name);
    // The name without its last segment; empty for a name without a namespace.
    public string Namespace => Name.LastIndexOf('/') is var slash and > 0 ? Name[..slash] : "";
}

/// <summary>Selects within a captured authorized set; it neither reads the catalogue nor establishes authorization.</summary>
public static class RepositoryScopeResolution
{
    public const int MaximumRepositories = CodeReadLimits.MaximumRepositories;
    public const long MaximumMatchWork = 32L * 1024 * 1024;

    public static IReadOnlyList<long> Resolve(IReadOnlyList<AuthorizedRepositoryName> authorized,
        IReadOnlyList<RepositorySelector>? selectors)
    {
        if (selectors is { Count: 0 }) throw Denied();
        var compiled = new Selection(selectors ?? []);
        var selected = new SortedSet<long>();
        var remaining = MaximumMatchWork;
        compiled.ResolveNames(authorized, ref remaining);
        foreach (var repository in authorized)
        {
            Spend(ref remaining, 1);
            if (selectors is null ? repository.Gone : !compiled.Matches(repository, ref remaining)) continue;
            selected.Add(repository.RepositoryId);
            if (selected.Count > MaximumRepositories) throw Invalid("The authorized scope exceeds 10000 repositories; use narrower selectors.");
        }
        if (selected.Count == 0) throw Denied();
        return Array.AsReadOnly(selected.ToArray());
    }

    // One request owns its matching budget and match markers, including ignored input reporting. Names without a forge are resolved once
    // before matching, as RepositoryNameMatch describes: an ambiguous name fails, an unmatched one is ignored.
    internal sealed class Selection
    {
        private readonly HashSet<long> _ids = [];
        private readonly HashSet<long> _seenIds = [];
        private readonly List<(RepositorySelector Selector, int[]? Pattern)> _names = [];
        private readonly HashSet<RepositorySelector> _seenNames = [];
        private readonly Dictionary<RepositorySelector, long> _resolved = [];
        private readonly RepositorySelector[] _selectors;
        public int NameCount => _names.Count;
        public Selection(IReadOnlyList<RepositorySelector> selectors)
        {
            if (selectors.Count > MaximumRepositories + 32) throw Invalid("Too many repository selectors.");
            _selectors = selectors.ToArray();
            var idCount = 0;
            foreach (var selector in _selectors)
            {
                switch (selector)
                {
                    case RepositoryIdSelector id when id.RepositoryId > 0:
                        if (++idCount > MaximumRepositories) throw Invalid("At most 10000 repository IDs may be selected.");
                        _ids.Add(id.RepositoryId);
                        break;
                    case RepositoryNameSelector name:
                        if (name.Provider is not null || name.ForgeOrigin is not null) ValidateForge(name.Provider, name.ForgeOrigin);
                        RepositoryNameMatch.Validate(name.Name);
                        _names.Add((name, null));
                        break;
                    case RepositoryGlobSelector glob:
                        if (glob.Provider is not null || glob.ForgeOrigin is not null) ValidateForge(glob.Provider, glob.ForgeOrigin);
                        _names.Add((glob, RepositoryGlob.Compile(glob.Pattern)));
                        break;
                    default: throw Invalid("A supported repository selector is required.");
                }
                if (_names.Count > 32) throw Invalid("At most 32 repository name or glob selectors are allowed.");
            }
        }
        public bool Matches(AuthorizedRepositoryName repository, ref long remaining)
        {
            var found = _ids.Contains(repository.RepositoryId);
            if (found) _seenIds.Add(repository.RepositoryId);
            // Names never select a repository gone from its forge; its ID does.
            if (repository.Gone) return found;
            foreach (var (selector, pattern) in _names)
            {
                var match = selector switch
                {
                    RepositoryNameSelector { Provider: null } name => _resolved.TryGetValue(name, out var id) && id == repository.RepositoryId,
                    RepositoryNameSelector name => SameForge(repository, name.Provider, name.ForgeOrigin!, ref remaining)
                        && Equal(repository.Name, name.Name, ref remaining),
                    RepositoryGlobSelector glob => (glob.Provider is null || SameForge(repository, glob.Provider, glob.ForgeOrigin!, ref remaining))
                        && RepositoryGlob.Matches(repository.Name, pattern!, ref remaining),
                    _ => false
                };
                if (match)
                {
                    _seenNames.Add(selector);
                    found = true;
                }
            }
            return found;
        }
        // Called before matching.
        public void ResolveNames(IReadOnlyList<AuthorizedRepositoryName> authorized, ref long remaining)
        {
            foreach (var (selector, _) in _names)
            {
                if (selector is not RepositoryNameSelector { Provider: null } name || _resolved.ContainsKey(name)) continue;
                var found = RepositoryNameMatch.Find(authorized, name.Name, ref remaining);
                if (found.Ambiguous) throw RepositoryNameMatch.Ambiguous(found);
                if (found.Match is { } match) _resolved.Add(name, match.RepositoryId);
            }
        }
        public IEnumerable<RepositorySelector> Ignored => _selectors.Where(x => x is RepositoryIdSelector id
            ? !_seenIds.Contains(id.RepositoryId) : !_seenNames.Contains(x)).Distinct();
    }

    public static string CanonicalName(string forgeOrigin, string name) => CodeRepositoryName.Canonical(forgeOrigin, name);

    private static void ValidateForge(string? provider, string? origin)
    {
        // Providers are named as ForgeProvider members (GitHub, GitLab, BitbucketCloud, Gitea, Forgejo, AzureDevOps, GenericGit, Gerrit).
        if (provider is null || !Enum.GetNames<Corfedo.Data.Entities.Catalog.ForgeProvider>().Contains(provider, StringComparer.Ordinal)
            || string.IsNullOrWhiteSpace(origin) || origin.Length > 512 || origin.Any(char.IsControl))
            throw Invalid("Repository names require a canonical provider and forge origin.");
    }

    private static bool SameForge(AuthorizedRepositoryName repository, string provider, string origin, ref long remaining) =>
        Equal(repository.Provider, provider, ref remaining) && Equal(repository.ForgeOrigin, origin, ref remaining);

    private static bool Equal(string left, string right, ref long remaining)
    {
        Spend(ref remaining, Math.Max(left.Length, right.Length));
        return left.Equals(right, StringComparison.OrdinalIgnoreCase);
    }

    internal static void Spend(ref long remaining, int amount) => RepositoryGlob.Spend(ref remaining, amount);
    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
    private static OperationFailure Denied() => new(FailureCode.PermissionDenied, "No authorized repositories match the requested scope.");
}
