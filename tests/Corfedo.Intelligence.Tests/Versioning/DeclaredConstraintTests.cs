using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Versioning;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;
using K = Corfedo.Data.Entities.Intelligence.AdvisoryEventKind;
using static Corfedo.Intelligence.Tests.Versioning.OsvEvaluationTests;

namespace Corfedo.Intelligence.Tests.Versioning;

[Trait("Category", "Unit")]
public sealed class DeclaredConstraintTests
{
    // npm ranges and PEP 440 specifiers admit the prereleases between their bounds, as advisory ranges order them; specifiers ignore a local label.
    [Fact]
    public void Npm_ranges_and_pep440_specifiers_admit_prereleases_by_order()
    {
        string Admitted(DeclaredConstraint constraint, string versions) => string.Join(' ', versions.Split(' ').Where(constraint.Admits));
        const string npm = "1.1.0 1.2.0-rc.1 1.2.0 1.9.0 2.0.0-rc.1 2.0.0";
        Assert.Equal("1.2.0 1.9.0 2.0.0-rc.1 2.0.0", Admitted(DeclaredConstraint.Npm(">=1.2.0")!, npm));
        Assert.Equal("1.2.0-rc.1 1.2.0 1.9.0", Admitted(DeclaredConstraint.Npm("^1.2")!, npm));
        const string pypi = "1.0 1.1rc1 1.1 1.1.post1 1.1+local 2.0.dev1 2.0";
        Assert.Equal("1.0 1.1rc1 1.1 1.1.post1 1.1+local", Admitted(DeclaredConstraint.Pep440("~=1.0")!, pypi));
        Assert.Equal("1.1rc1 1.1 1.1.post1 1.1+local", Admitted(DeclaredConstraint.Pep440("==1.1.*")!, pypi));
        Assert.Equal("1.1 1.1+local", Admitted(DeclaredConstraint.Pep440("==1.1")!, pypi));
        Assert.Equal("2.0.dev1 2.0", Admitted(DeclaredConstraint.Pep440(">1.1")!, pypi));
        Assert.Equal("1.0 1.1rc1 1.1.post1 2.0.dev1 2.0", Admitted(DeclaredConstraint.Pep440("!=1.1")!, pypi));
        Assert.Null(DeclaredConstraint.Npm("not a range"));
    }

    [Fact]
    public void Unmodelled_pep440_semantics_are_not_evaluated()
    {
        foreach (var unsupported in new[] { "===1.0", "==1.0+local", ">=1.0+local", "~=1", "<1.0.*", "==1.0a1.*", ">=1.0; python_version<'3'", "1.0" })
            Assert.Null(DeclaredConstraint.Pep440(unsupported));
    }

    [Fact]
    public void Git_only_entries_are_not_evaluable_without_a_listed_witness()
    {
        var git = Entry(E.GithubActions, AdvisoryRangeType.Git, (K.Introduced, "0"), (K.Fixed, "91becae76101cf87ce8cbfabe3af2622fc328fe5"));
        Assert.Equal(DeclaredOverlapKind.NotEvaluable, DeclaredConstraint.ActionSeries("1")!.Evaluate(git, Ordering(git)).Kind);
        Assert.Equal(DeclaredOverlapKind.Overlap, DeclaredConstraint.ActionSeries("1")!.Evaluate(git with { Versions = ["1.2.0"] }, Ordering(git)).Kind);
    }

    [Fact]
    [EcosystemGate(GateItem.IdentityRules, E.GithubActions)]
    public void Moving_action_tags_overlap_through_their_release_series()
    {
        var below = Entry(E.GithubActions, AdvisoryRangeType.Ecosystem, (K.Introduced, "0"), (K.Fixed, "46.0.1"));
        DeclaredOverlapKind Series(string release, OsvEntry entry) => DeclaredConstraint.ActionSeries(release)!.Evaluate(entry, Ordering(entry)).Kind;
        Assert.Equal(DeclaredOverlapKind.Overlap, Series("45", below));
        Assert.Equal(DeclaredOverlapKind.Overlap, Series("46", below));
        Assert.Equal(DeclaredOverlapKind.Overlap, Series("46.0", below));
        Assert.NotEqual(DeclaredOverlapKind.Overlap, Series("47", below));
        Assert.NotEqual(DeclaredOverlapKind.Overlap, Series("46.1", below));
        var listed = new OsvEntry { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.GithubActions, Versions = ["1"] };
        Assert.Equal(DeclaredOverlapKind.Overlap, Series("1", listed));
        Assert.NotEqual(DeclaredOverlapKind.Overlap, Series("2", listed));
        Assert.Null(DeclaredConstraint.ActionSeries("1.2.3"));
        Assert.Null(DeclaredConstraint.ActionSeries("main"));
    }
}
