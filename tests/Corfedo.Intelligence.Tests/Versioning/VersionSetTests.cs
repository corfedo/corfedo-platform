using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Versioning;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;
using K = Corfedo.Data.Entities.Intelligence.AdvisoryEventKind;
using R = Corfedo.Intelligence.Versioning.VersionSetRelation;
using static Corfedo.Intelligence.Tests.Versioning.OsvEvaluationTests;

namespace Corfedo.Intelligence.Tests.Versioning;

[Trait("Category", "Unit")]
public sealed class VersionSetTests
{
    private static DeclaredConstraint Declared(E ecosystem, string range) =>
        (ecosystem == E.Npm ? DeclaredConstraint.Npm(range) : DeclaredConstraint.Pep440(range)) ?? throw new ArgumentException(range);

    private static VersionDomain Domain(E ecosystem) => ecosystem == E.Npm ? VersionDomain.Npm : VersionDomain.Pep440;

    private static OsvEntry Fixed(E ecosystem, string introduced, string @fixed) =>
        Entry(ecosystem, AdvisoryRangeType.Ecosystem, (K.Introduced, introduced), (K.Fixed, @fixed));

    private static VersionSet Affected(E ecosystem, params OsvEntry[] group) => group.Aggregate(VersionSet.None(Domain(ecosystem)),
        (set, entry) => set.Union(AffectedVersions.Of(entry, Ordering(entry), Domain(ecosystem)).Known));

    private static R Relation(E ecosystem, string range, params OsvEntry[] group) => Declared(ecosystem, range).Versions!.RelationTo(Affected(ecosystem, group));

    [Fact]
    public void Npm_grammar_forms_relate_to_an_advisory_range()
    {
        var below2 = Fixed(E.Npm, "0", "2.0.0");
        Assert.Equal(R.Contained, Relation(E.Npm, "^1.2.0", below2));
        Assert.Equal(R.Contained, Relation(E.Npm, "~1.2.0", below2));
        Assert.Equal(R.Contained, Relation(E.Npm, "1.2.0 - 1.9.9", below2));
        Assert.Equal(R.Contained, Relation(E.Npm, "1.x || ^0.4", below2));
        // Every prerelease below the fix is affected too.
        Assert.Equal(R.Contained, Relation(E.Npm, "<2.0.0", below2));
        Assert.Equal(R.Partial, Relation(E.Npm, "*", below2));
        Assert.Equal(R.Partial, Relation(E.Npm, ">=1.5.0", below2));
        Assert.Equal(R.Partial, Relation(E.Npm, "^1.2.0 || ^2.0.0", below2));
        Assert.Equal(R.Disjoint, Relation(E.Npm, "^2.0.0", below2));
        Assert.Equal(R.Disjoint, Relation(E.Npm, "^1.2.0", Fixed(E.Npm, "2.0.0", "3.0.0")));
        // The fix inside the caret range: 1.4.0 and above are clean.
        Assert.Equal(R.Partial, Relation(E.Npm, "^1.2.0", Fixed(E.Npm, "0", "1.4.0")));
        // A range that ends at the fix's predecessor: 1.3.x ends where 1.4.0-0 begins.
        Assert.Equal(R.Contained, Relation(E.Npm, "~1.3.0", Fixed(E.Npm, "0", "1.4.0-0")));
        Assert.Equal(R.Empty, Relation(E.Npm, "1.2.3 3.2.1", below2));
        Assert.Equal(R.Disjoint, Relation(E.Npm, "^1.2.0"));
        // An exact version among other parts is a point.
        Assert.Equal(R.Partial, Relation(E.Npm, "1.1.5 || >1.1.6 <3", below2));
        Assert.Equal(R.Contained, Relation(E.Npm, "1.1.5 || 1.9.0", below2));
    }

    // Adjacent semver versions leave no gap: [1.2.3, 1.2.4-0) is the single version 1.2.3, so the range is a point.
    [Fact]
    public void Npm_gaps_between_successive_versions_hold_no_version()
    {
        var listed = new OsvEntry { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Npm, Versions = ["1.2.3"] };
        Assert.Equal(R.Contained, Relation(E.Npm, ">=1.2.3 <1.2.4-0", listed));
        Assert.Equal(R.Contained, Relation(E.Npm, ">=1.2.3-rc <1.2.3-rc.0", listed with { Versions = ["1.2.3-rc"] }));
        Assert.Equal(R.Partial, Relation(E.Npm, ">=1.2.3 <1.2.4", listed));
        // Nothing lies below 0.0.0-0.
        Assert.Equal(R.Empty, Relation(E.Npm, "<0.0.0-0", listed));
    }

    [Fact]
    public void Pep440_specifier_forms_relate_to_an_advisory_range()
    {
        var below2 = Fixed(E.Pypi, "0", "2.0");
        Assert.Equal(R.Contained, Relation(E.Pypi, "<2.0", below2));
        Assert.Equal(R.Contained, Relation(E.Pypi, ">=1.2,<2.0", below2));
        Assert.Equal(R.Contained, Relation(E.Pypi, "~=1.2", below2));
        Assert.Equal(R.Contained, Relation(E.Pypi, "==1.*", below2));
        Assert.Equal(R.Partial, Relation(E.Pypi, "", below2));
        Assert.Equal(R.Partial, Relation(E.Pypi, "<=2.0", below2));
        Assert.Equal(R.Partial, Relation(E.Pypi, "!=1.*", below2));
        Assert.Equal(R.Disjoint, Relation(E.Pypi, ">=2.0", below2));
        // ~=1.4.5 ends before 1.5.dev0; ==1.4.* before 1.5.dev0, so a fix at 1.5.dev0 contains both, at 1.5 it still does.
        Assert.Equal(R.Contained, Relation(E.Pypi, "~=1.4.5", Fixed(E.Pypi, "1.4.5", "1.5.dev0")));
        Assert.Equal(R.Contained, Relation(E.Pypi, "==1.4.*", Fixed(E.Pypi, "1.4.dev0", "1.5")));
        Assert.Equal(R.Partial, Relation(E.Pypi, "==1.4.*", Fixed(E.Pypi, "1.4", "1.5")));
        // >1.2 starts after every post-release of 1.2: an advisory up to 1.2.post5 is disjoint, one up to 1.2.0.1 is not.
        Assert.Equal(R.Disjoint, Relation(E.Pypi, ">1.2", Entry(E.Pypi, AdvisoryRangeType.Ecosystem, (K.Introduced, "0"), (K.LastAffected, "1.2.post5"))));
        Assert.Equal(R.Partial, Relation(E.Pypi, ">1.2", Entry(E.Pypi, AdvisoryRangeType.Ecosystem, (K.Introduced, "0"), (K.LastAffected, "1.2.0.1"))));
        Assert.Equal(R.Partial, Relation(E.Pypi, ">1.2.post1", Entry(E.Pypi, AdvisoryRangeType.Ecosystem, (K.Introduced, "0"), (K.LastAffected, "1.2.post5"))));
        Assert.Equal(R.Contained, Relation(E.Pypi, "==1.2.post3", Entry(E.Pypi, AdvisoryRangeType.Ecosystem, (K.Introduced, "0"), (K.LastAffected, "1.2.post5"))));
        Assert.Equal(R.Empty, Relation(E.Pypi, "<2,>=3", below2));
        Assert.Equal(R.Empty, Relation(E.Pypi, "<0.dev0", below2));
        // The next version after a development release is the next development release.
        Assert.Equal(R.Contained, Relation(E.Pypi, ">1.0.post1.dev3,<1.0.post1.dev5", new OsvEntry { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Pypi, Versions = ["1.0.post1.dev4"] }));
        // The next version after a final release is its first post-release's first development release.
        Assert.Equal(R.Contained, Relation(E.Pypi, ">=1.0,<=1.0.post0.dev0", new OsvEntry { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Pypi, Versions = ["1.0", "1.0.post0.dev0"] }));
        Assert.Equal(R.Partial, Relation(E.Pypi, ">=1.0,<=1.0.post0", new OsvEntry { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Pypi, Versions = ["1.0", "1.0.post0.dev0"] }));
    }

    // >V with V a prerelease excludes the post-releases of every later prerelease of V's release: no finite set holds it.
    [Fact]
    public void A_greater_than_prerelease_specifier_has_no_set()
    {
        Assert.Null(Declared(E.Pypi, ">1.0rc1").Versions);
        Assert.Null(Declared(E.Pypi, ">=1.0,>1.0.dev2").Versions);
        Assert.NotNull(Declared(E.Pypi, ">1.0rc1.post1").Versions);
    }

    [Fact]
    public void Events_fold_as_the_schema_says()
    {
        var npm = Declared(E.Npm, ">=0.0.0").Versions!;
        string Affected(params (K, string)[] events) => AffectedVersions.Of(Entry(E.Npm, AdvisoryRangeType.Semver, events), Ordering(Entry(E.Npm, AdvisoryRangeType.Semver)),
            VersionDomain.Npm).Known.Intersect(npm).ToString();
        Assert.Equal("[1.0.0, 1.0.0] ∪ (1.0.0, 2.0.0) ∪ [2.0.0, 2.0.0]", Affected((K.Introduced, "1.0.0"), (K.LastAffected, "2.0.0")));
        Assert.Equal("[0.0.0, 1.5.0) ∪ [3.0.0, 3.0.0] ∪ (3.0.0, 3.1.0)", Affected((K.Introduced, "3.0.0"), (K.Fixed, "1.5.0"), (K.Introduced, "0"), (K.Fixed, "3.1.0")));
        // Equal bounds keep their published order.
        Assert.Equal("{}", Affected((K.Introduced, "1.0.0"), (K.Fixed, "1.0.0")));
        Assert.Equal("[1.0.0, 1.0.0] ∪ (1.0.0, ∞)", Affected((K.LastAffected, "1.0.0"), (K.Introduced, "1.0.0")));
        Assert.Equal("[1.0.0, 1.0.0]", Affected((K.Introduced, "1.0.0"), (K.LastAffected, "1.0.0")));
        Assert.Equal("[1.0.0, 1.0.0] ∪ (1.0.0, 2.0.0)", Affected((K.Introduced, "1.0.0"), (K.Limit, "2.0.0"), (K.Limit, "1.5.0")));
    }

    // Listed versions are points; an unparseable bound or a range of another order leaves the entry not comparable, its
    // other parts still known; GIT ranges alone make it GIT-only; no range and no listed version make it empty.
    [Fact]
    public void Entries_report_whether_their_affected_versions_are_known()
    {
        EntryVersions Of(OsvEntry entry) => AffectedVersions.Of(entry, Ordering(entry), VersionDomain.Pep440);
        var torch = Of(Fixed(E.Pypi, "0", "2.6.0-NA") with { Versions = ["2.5.1"] });
        Assert.Equal((EntryComparability.NotComparable, "[2.5.1, 2.5.1]"), (torch.Comparability, torch.Known.ToString()));
        Assert.Equal(EntryComparability.NotComparable, Of(Entry(E.Pypi, AdvisoryRangeType.Semver, (K.Introduced, "0"), (K.Fixed, "2.0.0"))).Comparability);
        Assert.Equal(EntryComparability.NotComparable, Of(new() { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Pypi, Versions = ["1.0+cpu"] }).Comparability);
        var git = Of(Entry(E.Pypi, AdvisoryRangeType.Git, (K.Introduced, "0"), (K.Fixed, "91becae76101cf87ce8cbfabe3af2622fc328fe5")) with { Versions = ["1.0"] });
        Assert.Equal((EntryComparability.GitOnly, "[1.0, 1.0]"), (git.Comparability, git.Known.ToString()));
        Assert.Equal(EntryComparability.Comparable, Of(new() { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Pypi, Versions = ["1.0", "not a version"] }).Comparability);
        var empty = Of(new() { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Pypi });
        Assert.Equal((EntryComparability.Empty, VersionSet.None(VersionDomain.Pep440).ToString()), (empty.Comparability, empty.Known.ToString()));
    }

    public static TheoryData<E, string> Ranges() => new()
    {
        { E.Npm, "^1.2.3" }, { E.Npm, "~0.4.1" }, { E.Npm, "1.x || >=2.5.0-rc.1 <3" }, { E.Npm, "1.2.3 - 2.3.4" }, { E.Npm, "*" }, { E.Npm, ">1.0.0 <=1.0.1" },
        { E.Npm, "^0.0.3" }, { E.Npm, "<1.2.4-0" }, { E.Npm, "^5.0.7" }, { E.Npm, "1.2.3 || >1.2.4 <2" },
        { E.Pypi, "~=1.2.3" }, { E.Pypi, "==1.4.*" }, { E.Pypi, "!=1.4.*,>=1.0" }, { E.Pypi, ">1.2" }, { E.Pypi, ">1.2.post2" }, { E.Pypi, "<2.20" },
        { E.Pypi, ">=1.0rc1,<=2.0.post1" }, { E.Pypi, "!=1.5,~=1.4" }, { E.Pypi, "==1!1.*" }, { E.Pypi, "" }, { E.Pypi, ">=1.1.0.dev2,<1.1" }
    };

    // At every bound of both sets, and the versions next to them, membership equals the platform's own rules: Admits for the
    // range, OsvEvaluation for the advisory.
    [Theory]
    [MemberData(nameof(Ranges))]
    public void Membership_equals_the_platform_rules_at_every_bound(E ecosystem, string range)
    {
        var constraint = Declared(ecosystem, range);
        var domain = Domain(ecosystem);
        OsvEntry[] entries = ecosystem == E.Npm
            ?
            [
                Fixed(E.Npm, "0", "1.2.5"), Fixed(E.Npm, "1.0.0-rc.1", "2.0.0-0"), Entry(E.Npm, AdvisoryRangeType.Semver, (K.Introduced, "0.4.0"), (K.LastAffected, "0.4.9")),
                Entry(E.Npm, AdvisoryRangeType.Semver, (K.Introduced, "2.5.0"), (K.Limit, "2.9.9")), new() { OsvId = "TEST-2", AffectedOrdinal = 0, Ecosystem = E.Npm, Versions = ["1.0.1", "3.0.0"] }
            ]
            :
            [
                Fixed(E.Pypi, "0", "1.4.5"), Fixed(E.Pypi, "1.2.post1", "1.3.dev0"), Entry(E.Pypi, AdvisoryRangeType.Ecosystem, (K.Introduced, "1.4"), (K.LastAffected, "1.4.post3")),
                Fixed(E.Pypi, "1.1.0.dev3", "1.1a1"), Fixed(E.Pypi, "1!1.0", "1!1.5"), new() { OsvId = "TEST-2", AffectedOrdinal = 0, Ecosystem = E.Pypi, Versions = ["2.19", "1.5"] }
            ];
        var admitted = constraint.Versions!;
        foreach (var entry in entries)
        {
            var affected = AffectedVersions.Of(entry, Ordering(entry), domain).Known;
            foreach (var version in Probes(admitted.Bounds.Concat(affected.Bounds), ecosystem))
            {
                Assert.True(constraint.Admits(version) == admitted.Contains(version), $"{range} at {version}: Admits {constraint.Admits(version)}");
                var verdict = OsvEvaluation.Evaluate(entry, version, Ordering(entry)).Verdict == EntryVerdict.Affected;
                Assert.True(verdict == affected.Contains(version), $"{entry.Ranges.FirstOrDefault()?.Events.FirstOrDefault().Value} at {version}: Evaluate {verdict}");
            }
        }
    }

    // Each bound with the versions immediately around it in the grammar: prereleases, development and post-releases.
    private static IEnumerable<string> Probes(IEnumerable<string> bounds, E ecosystem) => bounds.Distinct().SelectMany(x => ecosystem == E.Npm
        ? new[] { x, x + ".0", x.Contains('-') ? x : x + "-0", x.Contains('-') ? x : x + "-rc.1" }
        : new[] { x, x + ".post0.dev0", x + ".post1", x.Contains("dev") ? x : x + ".dev0", x.Contains("dev") || x.Contains('a') ? x : x + "a1", x + ".0.1" })
        .Concat(ecosystem == E.Npm ? ["0.0.0-0", "0.0.0", "1.2.5-0", "2.0.0-0", "99.0.0"] : ["0.dev0", "0", "1.2", "1.2.post9", "1.2.0.1", "1.3", "1.3.dev0", "2.20.dev0", "1!0.9", "99"])
        .Where(x => (ecosystem == E.Npm ? VersionDomain.Npm : VersionDomain.Pep440).Scheme.Parse(x) is not null);
}
