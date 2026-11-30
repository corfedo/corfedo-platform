using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Repositories.Names;

/// <summary>
/// Finds the repository a name means within an authorized set; it neither reads the catalogue nor establishes authorization. A name is a
/// canonical name (forge host with port and path prefix, "/", current name) or its trailing whole segments, such as owner/name or name.
/// An HTTP(S) URL is reduced to host and path; surrounding slashes and a .git suffix are dropped. Names compare case-insensitively. An
/// exact canonical name wins; otherwise the name must end exactly one canonical name. Several repositories with the same canonical name
/// (a repository recreated on its forge) are ambiguous, and their candidate names repeat, so only their IDs tell them apart. Repositories
/// gone from their forge never match.
/// </summary>
public static class RepositoryNameMatch
{
    public const int MaximumNameLength = 1024, MaximumCandidates = 10;

    /// <summary>
    /// The repository the name means, or none: then the candidates of an ambiguous name are its matches, at most
    /// <see cref="MaximumCandidates"/> distinct canonical names in name order, and <see cref="Matches"/> the matching repositories with their IDs.
    /// </summary>
    public readonly record struct Result
    {
        public AuthorizedRepositoryName? Match { get; init; }
        public bool Ambiguous { get; init; }
        public IReadOnlyList<string> Candidates { get; init; }
        public IReadOnlyList<AuthorizedRepositoryName> Matches { get; init; }
    }

    public static Result Find(IReadOnlyList<AuthorizedRepositoryName> authorized, string name, ref long remaining)
    {
        var wanted = Normalize(name);
        List<AuthorizedRepositoryName> exact = [], trailing = [];
        foreach (var repository in authorized)
        {
            if (repository.Gone) continue;
            var canonical = repository.CanonicalName;
            RepositoryGlob.Spend(ref remaining, Math.Max(canonical.Length, wanted.Length));
            if (canonical.Equals(wanted, StringComparison.OrdinalIgnoreCase)) exact.Add(repository);
            else if (canonical.Length > wanted.Length && canonical[^(wanted.Length + 1)] == '/' && canonical.EndsWith(wanted, StringComparison.OrdinalIgnoreCase))
                trailing.Add(repository);
        }
        var matched = exact.Count > 0 ? exact : trailing;
        if (matched is [var single]) return new() { Match = single, Candidates = [], Matches = [] };
        if (matched.Count == 0) return new() { Candidates = [], Matches = [] };
        var matches = Array.AsReadOnly(matched.OrderBy(x => x.CanonicalName, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.RepositoryId)
            .Take(MaximumCandidates).ToArray());
        return new() { Ambiguous = true, Candidates = Names(matches.Select(x => x.CanonicalName)), Matches = matches };
    }

    /// <summary>The repository the name means; an ambiguous or unmatched name fails with its candidates.</summary>
    public static AuthorizedRepositoryName Single(IReadOnlyList<AuthorizedRepositoryName> authorized, string name, ref long remaining)
    {
        var found = Find(authorized, name, ref remaining);
        return found.Match ?? throw (found.Ambiguous ? Ambiguous(found) : NotFound(authorized, name, ref remaining));
    }

    public static OperationFailure Ambiguous(IReadOnlyList<string> candidates) =>
        new(FailureCode.AmbiguousRepository, "Several repositories have this name; use a canonical name.") { Candidates = candidates };

    /// <summary>The failure of an ambiguous match: one canonical name shared by several repositories can only be told apart by ID.</summary>
    public static OperationFailure Ambiguous(Result found) => found.Candidates.Count == 1
        ? new(FailureCode.AmbiguousRepository, "Several repositories have this canonical name; address one by its repository ID.") { Candidates = found.Candidates }
        : Ambiguous(found.Candidates);

    /// <summary>The failure of a name that matched no repository, with authorized names containing its last segment as candidates.</summary>
    public static OperationFailure NotFound(IReadOnlyList<AuthorizedRepositoryName> authorized, string name, ref long remaining)
    {
        var wanted = Normalize(name);
        var segment = wanted[(wanted.LastIndexOf('/') + 1)..];
        List<string> similar = [];
        foreach (var repository in authorized)
        {
            if (repository.Gone) continue;
            var canonical = repository.CanonicalName;
            RepositoryGlob.Spend(ref remaining, canonical.Length);
            if (canonical.Contains(segment, StringComparison.OrdinalIgnoreCase)) similar.Add(canonical);
        }
        return new(FailureCode.RepositoryNotFound, "No repository with this name is available.") { Candidates = Names(similar) };
    }

    // host/path of a URL; otherwise the name without surrounding slashes. Either without a .git suffix.
    public static string Normalize(string name)
    {
        Validate(name);
        var value = name.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp))
            value = url.Authority + url.AbsolutePath;
        value = value.Trim('/');
        value = value.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? value[..^4] : value;
        return value.Length > 0 ? value : throw Invalid();
    }

    public static void Validate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameLength || name.Any(char.IsControl)) throw Invalid();
    }

    private static IReadOnlyList<string> Names(IEnumerable<string> names) =>
        Array.AsReadOnly(names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Take(MaximumCandidates).ToArray());

    private static OperationFailure Invalid() =>
        new(FailureCode.InvalidArgument, $"A repository name requires 1–{MaximumNameLength} characters without control characters.");
}
