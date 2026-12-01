using Corfedo.Features.Search.State;
using System.Text;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Scope;

public sealed record SelectedSearchScope
{
    public required ResolvedScopeView View { get; init; }
    public required IReadOnlyList<SavedContextScopePin> Contexts { get; init; }
    public RepositoryDirectoryScope? Directory { get; init; }
    public IReadOnlyList<ScopeExclusion> Exclusions { get; init; } = [];
    public IReadOnlyList<ScopeExclusionTotal> ExclusionTotals { get; init; } = [];
    // Repositories the response names besides the selected ones: those an exact negated repository selector matched and the
    // undecided repositories an exclusion lists.
    public IReadOnlyList<ResolvedScopeRepository> Mentioned { get; init; } = [];
    // The versions behind each selected repository's positive depends_on: matches, in qualifier order.
    public IReadOnlyDictionary<long, IReadOnlyList<CodeSearchRepositoryDependency>> Dependencies { get; init; } =
        new Dictionary<long, IReadOnlyList<CodeSearchRepositoryDependency>>();

    public ResolvedSearchScope Summary() => new()
    {
        IncludedCount = View.Included.Count,
        ExcludedCount = View.Excluded.Count,
        Ignored = View.Ignored,
        Exclusions = Exclusions,
        ExclusionTotals = ExclusionTotals,
        Contexts = [.. Contexts.Select(x => new ResolvedScopeContext { ContextId = x.ContextId, Name = x.Name, Owner = x.Owner })],
    };
}

/// <summary>The repositories a depends_on: or affected_by: qualifier matches, and those its evidence cannot decide with the reason.</summary>
public sealed record ProjectionQualifierMatch
{
    public required IReadOnlySet<long> Matched { get; init; }
    public required IReadOnlyDictionary<long, ScopeExclusionReason> Undecided { get; init; }
    // For a positive depends_on:, the package versions behind each matched repository.
    public IReadOnlyDictionary<long, DependencyMatchVersions> Versions { get; init; } = new Dictionary<long, DependencyMatchVersions>();
}

/// <summary>
/// Why a repository matched a depends_on: qualifier: its installed versions that matched, newest first, or, for a package it has no
/// installed instance of, its declared constraints (under a version constraint, those that satisfied it).
/// </summary>
public sealed record DependencyMatchVersions
{
    // The package name as the evidence records it.
    public required string Package { get; init; }
    public IReadOnlyList<string> Installed { get; init; } = [];
    public IReadOnlyList<string> Declared { get; init; } = [];
}

/// <summary>Every selected and excluded repository of a read; it drives routing and confirmation and is never returned.</summary>
public sealed record ResolvedScopeView
{
    public IReadOnlyList<ResolvedScopeRepository> Included { get; init; } = [];
    public IReadOnlyList<ResolvedScopeRepository> Excluded { get; init; } = [];
    public IReadOnlyList<IgnoredScopeEntry> Ignored { get; init; } = [];
}

public sealed record ResolvedScopeRepository
{
    public required long RepositoryId { get; init; }
    public required string Name { get; init; }
    public required string Provider { get; init; }
    public required string ForgeOrigin { get; init; }
    public bool Archived { get; init; }
    public bool Fork { get; init; }
    public bool Public { get; init; }
}

public sealed record SavedContextScopePin
{
    public required Guid ContextId { get; init; }
    public required long Revision { get; init; }
    public required string Name { get; init; }
    public required SavedContextOwner Owner { get; init; }
}

/// <summary>Combines typed and parsed scope within an admitted immutable permission set; performs no database or engine calls.</summary>
public static class SearchScopeResolution
{
    /// <summary>
    /// The typed scope selects the base set (every authorized repository that is not gone from its forge when it names no repositories or
    /// contexts). Names, globs and regular expressions never match a gone repository; IDs, saved contexts and a directory still do. Each query
    /// clause narrows it, as in Sourcegraph: a positive qualifier must match and a union needs one of its alternatives; typed exclusions and
    /// negated qualifiers remove repositories. A depends_on: or affected_by: qualifier may leave a repository undecided, and so does a union
    /// none of whose alternatives matches when one of them is undecided. A repository that no clause rejects and one leaves undecided is left
    /// out of the selection and counted by reason under each undecided qualifier.
    /// </summary>
    public static SelectedSearchScope Resolve(RepositoryEntitlements authorized, SearchScope? request,
        IReadOnlyList<ScopeClause>? clauses = null, IReadOnlyDictionary<CodeScopeQualifier, ProjectionQualifierMatch>? projections = null)
    {
        request ??= new();
        clauses ??= [];
        projections ??= new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>();
        var qualifiers = ScopeClause.Leaves(clauses);

        // A scope has at most 32 qualifier alternatives, 32 saved contexts and 32 repository selectors besides repository IDs.
        if (clauses.Sum(x => x.Alternatives.Count) > 32 || request.ContextIds?.Count > 32 || request.ExcludedRepositories is null
            || request.Repositories?.Count > RepositoryScopeResolution.MaximumRepositories + 32
            || request.ExcludedRepositories.Count > RepositoryScopeResolution.MaximumRepositories + 32)
        {
            throw Invalid("Search scope exceeds its selector limits.");
        }

        ValidateDirectory(request.Directory);
        var contextNames = new List<ContextScopeQualifier>();
        var regexes = new Dictionary<RepositoryScopeQualifier, RepositoryNameMatcher>();
        foreach (var clause in clauses)
        {
            if (clause.Alternatives.Count == 0 || (clause.Alternatives.Count > 1 && clause.Alternatives.Any(x => x.Excluded)))
            {
                throw Invalid("A scope union requires positive alternatives.");
            }
        }

        foreach (var qualifier in qualifiers)
        {
            switch (qualifier)
            {
                case RepositoryScopeQualifier repository:
                    regexes[repository] = repository.Matcher ?? RepositoryNameMatcher.CompileMatcher(repository.Selector.Pattern);
                    break;
                case ContextScopeQualifier context:
                    contextNames.Add(context);
                    break;
                case OrganizationScopeQualifier or RepositoryMetadataScopeQualifier:
                    break;
                case DependencyScopeQualifier or AdvisoryScopeQualifier:
                    if (!projections.ContainsKey(qualifier)) throw new InvalidOperationException($"A {Field(qualifier)}: qualifier was not resolved.");
                    break;
                default:
                    throw Invalid("Unknown search scope qualifier.");
            }
        }

        if (contextNames.Count + (request.ContextIds?.Count ?? 0) > 32) throw Invalid("At most 32 saved contexts may be selected.");
        var include = new RepositoryScopeResolution.Selection(request.Repositories ?? []);
        var exclude = new RepositoryScopeResolution.Selection(request.ExcludedRepositories);
        if (include.NameCount + exclude.NameCount + regexes.Count > 32) throw Invalid("At most 32 repository name, glob or regex selectors are allowed.");

        var implicitIncludes = request.Repositories is null && request.ContextIds is null;
        var ignored = new List<IgnoredScopeEntry>();
        var selectedContexts = new Dictionary<Guid, OwnedRepositoryContext>();
        var work = RepositoryScopeResolution.MaximumMatchWork;
        include.ResolveNames(authorized.Names, ref work);
        exclude.ResolveNames(authorized.Names, ref work);
        foreach (var contextId in request.ContextIds ?? [])
        {
            if (contextId == Guid.Empty) throw Invalid("A saved context identifier must be nonempty.");
            var context = authorized.Contexts.FirstOrDefault(x =>
            {
                RepositoryScopeResolution.Spend(ref work, 1);
                return x.ContextId == contextId;
            });
            if (context is null) ignored.Add(new IgnoredContextSelection { ContextId = contextId });
            else selectedContexts.TryAdd(contextId, context);
        }

        // A named context that is unknown is reported and matches no repository.
        var namedContexts = new Dictionary<ContextScopeQualifier, OwnedRepositoryContext?>();
        foreach (var named in contextNames)
        {
            var found = SavedContextNames.Find(authorized.Contexts, named.Name, ref work);
            if (found is null) ignored.Add(new IgnoredContextSelection { Name = named.Name, Excluded = named.Excluded });
            namedContexts[named] = found;
        }

        var exclusions = new Dictionary<(CodeScopeQualifier Qualifier, ScopeExclusionReason Reason), (int Count, List<ResolvedScopeRepository> Named)>();
        var namedExclusions = new List<ResolvedScopeRepository>();
        var matchedRegexes = new HashSet<RepositoryScopeQualifier>();
        var matchedOrganizations = new HashSet<OrganizationScopeQualifier>();
        var included = new List<ResolvedScopeRepository>();
        var excluded = new List<ResolvedScopeRepository>();
        long bytes = 0;
        var undecided = new HashSet<CodeScopeQualifier>();
        // The undecided repositories by qualifier kind and reason, each counted once however many qualifiers of the kind left it undecided.
        var totals = new Dictionary<(string Kind, ScopeExclusionReason Reason), int>();
        // Each qualifier matches once per repository: true, false, or null when its evidence cannot decide.
        var matches = new Dictionary<CodeScopeQualifier, bool?>(qualifiers.Count);
        foreach (var repository in authorized.Names)
        {
            RepositoryScopeResolution.Spend(ref work, 1);
            // A repository gone from its forge is selected only by its ID: an ID selector, a saved context or a directory.
            var selected = (implicitIncludes && (!repository.Gone || request.Directory?.RepositoryId == repository.RepositoryId))
                | include.Matches(repository, ref work);
            var removed = exclude.Matches(repository, ref work);
            // Membership arrays stay in the leased cache; avoid an unbounded per-request union of private context IDs.
            foreach (var context in selectedContexts.Values)
            {
                selected |= Member(context, repository.RepositoryId, ref work);
            }

            var canonical = regexes.Count == 0 ? "" : repository.CanonicalName;
            foreach (var qualifier in qualifiers) matches[qualifier] = Match(qualifier);

            undecided.Clear();
            foreach (var clause in clauses)
            {
                if (clause.Alternatives is [var single])
                {
                    if (matches[single] is { } match)
                    {
                        if (!single.Excluded) selected &= match;
                        else removed |= match;
                    }
                    else undecided.Add(single);
                }
                else if (!clause.Alternatives.Any(x => matches[x] == true))
                {
                    var open = clause.Alternatives.Where(x => matches[x] is null).ToArray();
                    if (open.Length == 0) selected = false;
                    else undecided.UnionWith(open);
                }
            }

            // Undecided repositories count only when every other selector keeps them.
            if (selected && !removed && undecided.Count != 0
                && (request.Directory is null || request.Directory.RepositoryId == repository.RepositoryId))
            {
                selected = false;
                foreach (var projected in undecided)
                {
                    var reason = projections[projected].Undecided[repository.RepositoryId];
                    var (count, named) = exclusions.GetValueOrDefault((projected, reason), (0, []));
                    if (named.Count < ScopeExclusion.MaximumNamed) named.Add(Named(repository));
                    exclusions[(projected, reason)] = (count + 1, named);
                }

                foreach (var key in undecided.Select(x => (Field(x), projections[x].Undecided[repository.RepositoryId])).Distinct())
                {
                    totals[key] = totals.GetValueOrDefault(key) + 1;
                }
            }

            if (!selected || (request.Directory is { } directory && directory.RepositoryId != repository.RepositoryId)) continue;
            var target = removed ? excluded : included;
            // Each row is estimated at 128 bytes plus its UTF-16 strings; the resolved scope holds at most 16 MiB.
            bytes += 128L + 2L * (repository.Name.Length + repository.Provider.Length + repository.ForgeOrigin.Length);
            if (bytes > 16L * 1024 * 1024)
            {
                throw new OperationFailure(FailureCode.ResourceExhausted, "Resolved scope metadata exceeds its memory limit.");
            }

            target.Add(Named(repository));
            if (included.Count > RepositoryScopeResolution.MaximumRepositories)
            {
                throw Invalid("The authorized scope exceeds 10000 repositories; use narrower selectors.");
            }

            bool? Match(CodeScopeQualifier qualifier)
            {
                switch (qualifier)
                {
                    case RepositoryScopeQualifier repositoryQualifier:
                        var match = !repository.Gone && regexes[repositoryQualifier].Matches(canonical, ref work);
                        if (match) matchedRegexes.Add(repositoryQualifier);
                        if (match && qualifier.Excluded && regexes[repositoryQualifier].IsLiteral) namedExclusions.Add(Named(repository));
                        return match;
                    case ContextScopeQualifier context:
                        return namedContexts[context] is { } found && Member(found, repository.RepositoryId, ref work);
                    case OrganizationScopeQualifier organization:
                        RepositoryScopeResolution.Spend(ref work, repository.Name.Length);
                        if (repository.Namespace.Length == 0
                            || !repository.Namespace.Equals(organization.Namespace, StringComparison.OrdinalIgnoreCase)) return false;
                        matchedOrganizations.Add(organization);
                        return true;
                    case RepositoryMetadataScopeQualifier metadata:
                        return Metadata(metadata, repository);
                    default:
                        var projection = projections[qualifier];
                        return projection.Undecided.ContainsKey(repository.RepositoryId) ? null : projection.Matched.Contains(repository.RepositoryId);
                }
            }
        }

        // A scope that matches no authorized repository is an empty selection, reported with its ignored entries; a directory addresses
        // one repository and requires access to it.
        if (included.Count == 0 && request.Directory is not null)
        {
            throw new OperationFailure(FailureCode.PermissionDenied, "No authorized repositories match the requested scope.");
        }

        ignored.AddRange(include.Ignored.Select(x => new IgnoredRepositorySelection { Selector = x }));
        ignored.AddRange(exclude.Ignored.Select(x => new IgnoredRepositorySelection { Selector = x, Excluded = true }));
        ignored.AddRange(regexes.Keys.Where(x => !matchedRegexes.Contains(x))
            .Select(x => new IgnoredRepositorySelection { Selector = x.Selector, Excluded = x.Excluded }));
        ignored.AddRange(qualifiers.OfType<OrganizationScopeQualifier>().Where(x => !matchedOrganizations.Contains(x))
            .Select(x => new IgnoredOrganizationSelection { Namespace = x.Namespace, Excluded = x.Excluded }));
        return new()
        {
            View = new() { Included = included.AsReadOnly(), Excluded = excluded.AsReadOnly(), Ignored = ignored.AsReadOnly() },
            Contexts = Array.AsReadOnly(selectedContexts.Values.Concat(namedContexts.Values.OfType<OwnedRepositoryContext>())
                .DistinctBy(x => x.ContextId).OrderBy(x => x.ContextId)
                .Select(x => new SavedContextScopePin { ContextId = x.ContextId, Revision = x.Revision, Name = x.Name, Owner = x.Owner })
                .ToArray()),
            Directory = request.Directory is null ? null : request.Directory with { },
            Exclusions = Array.AsReadOnly(exclusions
                .OrderBy(x => Field(x.Key.Qualifier), StringComparer.Ordinal).ThenBy(x => Value(x.Key.Qualifier), StringComparer.Ordinal)
                .ThenBy(x => x.Key.Qualifier.Excluded).ThenBy(x => x.Key.Reason)
                .Select(x => new ScopeExclusion
                {
                    Qualifier = Field(x.Key.Qualifier),
                    Value = Value(x.Key.Qualifier),
                    Negated = x.Key.Qualifier.Excluded,
                    Reason = x.Key.Reason,
                    Repositories = x.Value.Count,
                    RepositoryIds = x.Value.Named.Select(r => r.RepositoryId).ToArray(),
                }).ToArray()),
            ExclusionTotals = Array.AsReadOnly(totals.OrderBy(x => x.Key.Kind, StringComparer.Ordinal).ThenBy(x => x.Key.Reason)
                .Select(x => new ScopeExclusionTotal { Qualifier = x.Key.Kind, Reason = x.Key.Reason, Repositories = x.Value }).ToArray()),
            Mentioned = Array.AsReadOnly(namedExclusions.Concat(exclusions.Values.SelectMany(x => x.Named)).DistinctBy(x => x.RepositoryId).ToArray()),
            Dependencies = Dependencies(included, qualifiers, projections),
        };
    }

    private static Dictionary<long, IReadOnlyList<CodeSearchRepositoryDependency>> Dependencies(List<ResolvedScopeRepository> included,
        IReadOnlyList<CodeScopeQualifier> qualifiers, IReadOnlyDictionary<CodeScopeQualifier, ProjectionQualifierMatch> projections)
    {
        var dependencies = new Dictionary<long, IReadOnlyList<CodeSearchRepositoryDependency>>();
        var positive = qualifiers.OfType<DependencyScopeQualifier>().Where(x => !x.Excluded).Distinct().ToArray();
        if (positive.Length == 0) return dependencies;
        foreach (var repository in included)
        {
            var rows = positive.Select(x => (Value: Value(x), Versions: projections[x].Versions.GetValueOrDefault(repository.RepositoryId)))
                .Where(x => x.Versions is not null).DistinctBy(x => x.Value)
                .Select(x => new CodeSearchRepositoryDependency
                {
                    Value = x.Value,
                    Package = x.Versions!.Package,
                    Installed = x.Versions.Installed,
                    Declared = x.Versions.Declared,
                }).ToArray();
            if (rows.Length != 0) dependencies[repository.RepositoryId] = rows;
        }

        return dependencies;
    }

    private static ResolvedScopeRepository Named(AuthorizedRepositoryName repository) => new()
    {
        RepositoryId = repository.RepositoryId,
        Name = repository.Name,
        Provider = repository.Provider,
        ForgeOrigin = repository.ForgeOrigin,
        Archived = repository.Archived,
        Fork = repository.Fork,
        Public = repository.Visibility == RepositoryVisibility.Public,
    };

    private static string Field(CodeScopeQualifier qualifier) => qualifier is AdvisoryScopeQualifier ? "affected_by" : "depends_on";

    /// <summary>
    /// The value of a depends_on: or affected_by: qualifier as written: ecosystem/package with an optional @constraint, or the advisory ID.
    /// </summary>
    internal static string Value(CodeScopeQualifier qualifier) => qualifier switch
    {
        DependencyScopeQualifier dependency => dependency.Ecosystem + "/" + dependency.Package
            + (dependency.VersionConstraint is null ? "" : "@" + dependency.VersionConstraint),
        AdvisoryScopeQualifier advisory => advisory.Identifier,
        _ => throw new ArgumentOutOfRangeException(nameof(qualifier)),
    };

    private static bool Member(OwnedRepositoryContext context, long repositoryId, ref long work)
    {
        // A binary search over the context's sorted repository IDs.
        RepositoryScopeResolution.Spend(ref work, 1 + (int)Math.Log2(Math.Max(1, context.RepositoryIds.Count)));
        return ReadScopeValidation.Contains(context.RepositoryIds, repositoryId);
    }

    private static bool Metadata(RepositoryMetadataScopeQualifier qualifier, AuthorizedRepositoryName repository) => qualifier.Field switch
    {
        RepositoryMetadataField.Archived => Flag(qualifier.Value, repository.Archived),
        RepositoryMetadataField.Fork => Flag(qualifier.Value, repository.Fork),
        _ => qualifier.Value switch
        {
            "any" => true,
            "public" => repository.Visibility == RepositoryVisibility.Public,
            "private" => repository.Visibility == RepositoryVisibility.Private,
            _ => throw Invalid("visibility: must be any, public or private."),
        },
    };

    private static bool Flag(string value, bool set) => value switch
    {
        "yes" => true,
        "no" => !set,
        "only" => set,
        _ => throw Invalid("Repository metadata filters must be yes, no or only."),
    };

    internal static CodeFilter? DirectoryFilter(RepositoryDirectoryScope? directory)
    {
        ValidateDirectory(directory);
        if (directory is null) return null;
        // Match repository-relative paths below the literal directory prefix.
        var pattern = new StringBuilder("^");
        foreach (var c in directory.Prefix)
        {
            if ("\\.^$|?*+()[]{}".Contains(c, StringComparison.Ordinal)) pattern.Append('\\');
            pattern.Append(c);
        }
        pattern.Append('/');
        return new() { Filter = CodeFilterKind.PathRegex, Text = pattern.ToString() };
    }

    internal static SelectedSearchScope Confirm(SelectedSearchScope original, RepositoryEntitlements authorized, long[] delivery)
    {
        // A context is an immutable selection input for this read. Changed membership requires a new search, never silently refreshed pins.
        foreach (var pin in original.Contexts)
        {
            if (!authorized.Contexts.Any(x => x.ContextId == pin.ContextId && x.Revision == pin.Revision))
            {
                throw new OperationFailure(FailureCode.Conflict, "The saved repository context scope changed; start a new search.");
            }
        }

        var included = delivery.ToHashSet();
        var named = original.View.Included.Concat(original.View.Excluded).Concat(original.Mentioned).Select(x => x.RepositoryId).ToHashSet();
        var current = authorized.Names.Where(x => named.Contains(x.RepositoryId)).ToDictionary(x => x.RepositoryId);
        long bytes = 0;
        return original with
        {
            View = original.View with
            {
                Included = Filter(original.View.Included, included),
                Excluded = Filter(original.View.Excluded, null),
            },
            Mentioned = Filter(original.Mentioned, null),
        };

        IReadOnlyList<ResolvedScopeRepository> Filter(IReadOnlyList<ResolvedScopeRepository> rows, HashSet<long>? allowed) =>
            Array.AsReadOnly(rows.Where(x => (allowed is null || allowed.Contains(x.RepositoryId)) && current.ContainsKey(x.RepositoryId))
                .Select(x =>
                {
                    var name = current[x.RepositoryId];
                    // The same 128-byte row estimate and 16 MiB bound as the resolution.
                    bytes += 128L + 2L * (name.Name.Length + name.Provider.Length + name.ForgeOrigin.Length);
                    if (bytes > 16L * 1024 * 1024)
                    {
                        throw new OperationFailure(FailureCode.ResourceExhausted, "Resolved scope metadata exceeds its memory limit.");
                    }

                    return x with { Name = name.Name, Provider = name.Provider, ForgeOrigin = name.ForgeOrigin };
                }).ToArray());
    }

    internal static void ValidateDirectory(RepositoryDirectoryScope? directory)
    {
        if (directory is null) return;
        if (directory.RepositoryId <= 0 || !CodeReadPath.Valid(directory.Prefix))
        {
            throw Invalid("Directory scope requires one repository and a repository path of at most 4096 UTF-8 bytes.");
        }
    }

    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
}
