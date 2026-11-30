using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Search.State;

namespace Corfedo.Features.Tests.Search.Reads;

[Trait("Category", "Unit")]
public sealed class CodeAddressingTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly string A = new('a', 40), B = "aaaaaaa" + new string('b', 33), C = new('c', 40);

    private static AuthorizedRepositoryName Repository(long id, string name = "owner/project", string origin = "https://github.com") =>
        new() { RepositoryId = id, Name = name, Provider = "GitHub", ForgeOrigin = origin, IndexingEnabled = true };
    private static CachedBuildRoute Build(string commit) => new() { BuildId = Guid.NewGuid(), Commit = commit, Ref = "HEAD", Replicas = [] };
    private static CachedRepositoryRoute Route(CachedBuildRoute? serving, CachedBuildRoute? retained = null, int retainedSeconds = 30) =>
        new() { RepositoryId = 1, Serving = serving, Retained = retained, RetainUntil = retained is null ? null : Now.AddSeconds(retainedSeconds) };

    // A canonical name, or trailing whole segments of exactly one authorized canonical name, resolves case-insensitively; a URL and a
    // .git suffix are accepted. An ambiguous name lists the authorized matches, an unmatched one authorized names containing its last
    // segment; an unauthorized name and an unknown name fail identically.
    [Fact]
    public void Repository_names_resolve_canonically_or_by_unique_trailing_segments()
    {
        var authorized = new[] { Repository(1), Repository(2, origin: "https://git.example:8443/forge"), Repository(3, "owner/other") };
        Assert.Equal(2, CodeAddressing.Repository(authorized, "GIT.EXAMPLE:8443/forge/Owner/Project", null).RepositoryId);
        Assert.Equal(3, CodeAddressing.Repository(authorized, "OWNER/other", null).RepositoryId);
        Assert.Equal(3, CodeAddressing.Repository(authorized, "other", null).RepositoryId);
        Assert.Equal(3, CodeAddressing.Repository(authorized, "https://github.com/Owner/Other.git/", null).RepositoryId);
        foreach (var name in new[] { "owner/project", "project" })
        {
            var ambiguous = Assert.Throws<OperationFailure>(() => CodeAddressing.Repository(authorized, name, null));
            Assert.Equal(FailureCode.AmbiguousRepository, ambiguous.Code);
            Assert.Equal(["git.example:8443/forge/owner/project", "github.com/owner/project"], ambiguous.Candidates);
        }
        Assert.Equal(1, CodeAddressing.Repository(authorized[..1], "owner/project", null).RepositoryId);
        Assert.Equal(FailureCode.RepositoryNotFound, Assert.Throws<OperationFailure>(() => CodeAddressing.Repository(authorized, "ject", null)).Code);
        var similar = Assert.Throws<OperationFailure>(() => CodeAddressing.Repository(authorized, "owner/oth", null));
        Assert.Equal(FailureCode.RepositoryNotFound, similar.Code); Assert.Equal(["github.com/owner/other"], similar.Candidates);
        var unauthorized = Assert.Throws<OperationFailure>(() => CodeAddressing.Repository(authorized[2..], "github.com/owner/project", null));
        var unknown = Assert.Throws<OperationFailure>(() => CodeAddressing.Repository(authorized, "github.com/owner/missing", null));
        Assert.Equal((FailureCode.RepositoryNotFound, unknown.Message, 0), (unauthorized.Code, unauthorized.Message, unauthorized.Candidates.Count));
        Assert.Empty(unknown.Candidates);
        foreach (var invalid in new[] { "", "/", ".git", "owner/\nproject", new string('x', 1025) })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeAddressing.Repository(authorized, invalid, null)).Code);
    }

    // An identifier resolves only within the authorized set, failing like an unknown name otherwise; it excludes a name.
    [Fact]
    public void Repository_identifiers_resolve_within_the_authorized_set()
    {
        var authorized = new[] { Repository(1), Repository(3, "owner/other") };
        Assert.Equal("owner/other", CodeAddressing.Repository(authorized, null, 3).Name);
        var unauthorized = Assert.Throws<OperationFailure>(() => CodeAddressing.Repository(authorized, null, 2));
        Assert.Equal(FailureCode.RepositoryNotFound, unauthorized.Code);
        foreach (var (name, id) in new (string?, long?)[] { ("owner/other", 3), (null, 0), (null, -1), (null, null) })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeAddressing.Repository(authorized, name, id)).Code);
    }

    // A revision is a full SHA or a hexadecimal prefix of at least 7 characters, compared in lowercase.
    [Theory]
    [InlineData("AAAAAAA", "aaaaaaa")] [InlineData("0123456789abcdef0123456789abcdef01234567", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData("aaaaaa", null)] [InlineData("aaaaaag", null)] [InlineData("main", null)] [InlineData("refs/heads/main", null)]
    public void Revisions_are_hexadecimal_prefixes_of_at_least_seven_characters(string revision, string? expected)
    {
        if (expected is not null) Assert.Equal(expected, CodeAddressing.Revision(revision));
        else Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeAddressing.Revision(revision)).Code);
    }

    // Without a revision the serving build; with one the serving, then the retained build while retained; otherwise stale with the
    // serving revision. A prefix of both commits is rejected, and a commit shared by both builds resolves to the serving build.
    [Fact]
    public void Revisions_resolve_to_the_serving_or_retained_build_and_never_substitute()
    {
        var repository = Repository(1); var serving = Build(C); var retained = Build(A); var route = Route(serving, retained);
        Assert.Equal((serving.BuildId, C), Resolve(route, null));
        Assert.Equal((serving.BuildId, C), Resolve(route, "ccccccc"));
        Assert.Equal((retained.BuildId, A), Resolve(route, "aaaaaaa"));
        var stale = CodeAddressing.Build(repository, route, "ddddddd", null, Now);
        Assert.Equal((null, true, null, C), (stale.BuildId, stale.Address.Stale, stale.Address.Revision, stale.Address.CurrentRevision));
        var expired = CodeAddressing.Build(repository, Route(serving, retained, -1), "aaaaaaa", null, Now);
        Assert.Equal((null, true, C), (expired.BuildId, expired.Address.Stale, expired.Address.CurrentRevision));
        var both = Route(Build(B), retained);
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeAddressing.Build(repository, both, "aaaaaaa", null, Now)).Code);
        Assert.Equal((both.Serving!.BuildId, B), Resolve(both, "aaaaaaab"));
        Assert.Equal((retained.BuildId, A), Resolve(both, "aaaaaaaa"));
        var same = Route(Build(A), Build(A));
        Assert.Equal((same.Serving!.BuildId, A), Resolve(same, A));
        var unpublished = CodeAddressing.Build(repository, Route(null), "aaaaaaa", null, Now);
        Assert.Equal((null, false, null), (unpublished.BuildId, unpublished.Address.Stale, unpublished.Address.Revision));

        (Guid?, string?) Resolve(CachedRepositoryRoute value, string? revision)
        {
            var (build, address) = CodeAddressing.Build(repository, value, revision, null, Now);
            Assert.False(address.Stale); Assert.Equal("github.com/owner/project", address.Repository);
            return (build, address.Revision);
        }
    }

    // A continuation stays on its build while it is serving or retained, regardless of revision, and is stale with the serving revision afterwards.
    [Fact]
    public void Continuations_stay_on_their_build_until_retention_ends()
    {
        var repository = Repository(1); var serving = Build(C); var retained = Build(A);
        var kept = CodeAddressing.Build(repository, Route(serving, retained), null, retained.BuildId, Now);
        Assert.Equal((retained.BuildId, A, false), (kept.BuildId, kept.Address.Revision, kept.Address.Stale));
        var expired = CodeAddressing.Build(repository, Route(serving, retained, -1), null, retained.BuildId, Now);
        Assert.Equal((null, true, C), (expired.BuildId, expired.Address.Stale, expired.Address.CurrentRevision));
        var retired = CodeAddressing.Build(repository, Route(serving), null, Guid.NewGuid(), Now);
        Assert.Equal((null, true, C), (retired.BuildId, retired.Address.Stale, retired.Address.CurrentRevision));
    }
}
