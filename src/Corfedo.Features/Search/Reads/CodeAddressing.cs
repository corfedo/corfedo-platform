using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Repositories.Names;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Search.State;

namespace Corfedo.Features.Search.Reads;

/// <summary>The repository and build an addressed read resolved to.</summary>
public sealed record ResolvedCodeAddress
{
    public required long RepositoryId { get; init; }
    // The canonical name.
    public required string Repository { get; init; }
    // The resolved build's full commit SHA; null when the read is stale or the repository has no serving build.
    public string? Revision { get; init; }
    // The serving build's commit when the requested revision or continued build is neither serving nor retained.
    public string? CurrentRevision { get; init; }
    public bool Stale { get; init; }
    internal string? ServingRevision { get; init; }
    internal ResolvedCodeAddress AsStale() => this with { Stale = true, Revision = null, CurrentRevision = ServingRevision };
}

/// <summary>Resolves single-repository addresses within a captured authorized set; it never establishes authorization.</summary>
internal static class CodeAddressing
{
    // Unknown and unauthorized repositories are indistinguishable; names match as RepositoryNameMatch describes, and candidates are
    // authorized names only.
    public static AuthorizedRepositoryName Repository(IReadOnlyList<AuthorizedRepositoryName> authorized, string? name, long? id)
    {
        if (id is not null)
        {
            if (name is not null || id <= 0)
                throw new OperationFailure(FailureCode.InvalidArgument, "Address a repository by either a positive identifier or a name.");
            return authorized.FirstOrDefault(x => x.RepositoryId == id)
                ?? throw new OperationFailure(FailureCode.RepositoryNotFound, "No repository with this identifier is available.");
        }
        if (name is null) throw new OperationFailure(FailureCode.InvalidArgument, "Address a repository by either a positive identifier or a name.");
        var work = RepositoryScopeResolution.MaximumMatchWork;
        return RepositoryNameMatch.Single(authorized, name, ref work);
    }

    // A full commit SHA or a unique hexadecimal prefix of at least 7 characters.
    public static string? Revision(string? revision)
    {
        if (revision is null) return null;
        if (revision.Length is < 7 or > 64 || !revision.All(char.IsAsciiHexDigit))
            throw new OperationFailure(FailureCode.InvalidArgument, "A revision is a commit SHA or a hexadecimal prefix of at least 7 characters.");
        return revision.ToLowerInvariant();
    }

    /// <summary>
    /// A continuation stays on its build while that build is serving or retained, and is stale afterwards. Otherwise, without
    /// a revision, the serving build; with one, the serving build whose commit has the revision as prefix, then the retained
    /// build until its retention ends; no match is stale. The serving build wins when both have the same commit.
    /// </summary>
    internal static (Guid? BuildId, ResolvedCodeAddress Address) Build(AuthorizedRepositoryName repository,
        CachedRepositoryRoute? publication, string? revision, Guid? continued, DateTimeOffset now)
    {
        var serving = publication?.Serving;
        var address = new ResolvedCodeAddress { RepositoryId = repository.RepositoryId, Repository = repository.CanonicalName,
            ServingRevision = serving?.Commit };
        if (continued is { } build)
            return Resolves(publication, build, now) is { } route ? (build, address with { Revision = route.Commit }) : (null, address.AsStale());
        if (serving is null) return (null, address);
        if (revision is null || Matches(serving, revision))
        {
            var retained = publication!.Retained;
            if (revision is not null && retained?.Commit != serving.Commit && Matches(retained, revision) && publication.RetainUntil > now)
                throw Ambiguous();
            return (serving.BuildId, address with { Revision = serving.Commit });
        }
        if (Matches(publication!.Retained, revision) && publication.RetainUntil > now)
            return (publication.Retained!.BuildId, address with { Revision = publication.Retained.Commit });
        return (null, address.AsStale());
    }

    // The serving build, or the retained build for a read admitted before its retention ended.
    internal static CachedBuildRoute? Resolves(CachedRepositoryRoute? publication, Guid build, DateTimeOffset admittedAt) =>
        publication?.Serving?.BuildId == build ? publication.Serving
        : publication?.Retained?.BuildId == build && publication.RetainUntil > admittedAt ? publication.Retained : null;

    private static bool Matches(CachedBuildRoute? build, string revision) =>
        build?.Commit is { } commit && commit.StartsWith(revision, StringComparison.Ordinal);
    private static OperationFailure Ambiguous() =>
        new(FailureCode.InvalidArgument, "The revision prefix matches more than one build; use a longer prefix.");

    public static void RequirePath(string? path)
    {
        if (!CodeReadPath.Valid(path))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "A repository path is required: names separated by '/', none of them empty, '.' or '..', and no control characters.");
    }
}
