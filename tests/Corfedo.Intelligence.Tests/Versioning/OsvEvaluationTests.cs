using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Versioning;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;
using K = Corfedo.Data.Entities.Intelligence.AdvisoryEventKind;

namespace Corfedo.Intelligence.Tests.Versioning;

[Trait("Category", "Unit")]
public sealed class OsvEvaluationTests
{
    private static readonly E[] AdvisoryEcosystems = [E.Npm, E.Cargo, E.Pypi, E.Go, E.Rubygems, E.Maven, E.Nuget, E.Hex, E.Pub, E.Hackage, E.Packagist, E.GithubActions];

    public static TheoryData<E> Ecosystems() => [.. AdvisoryEcosystems];

    internal static OsvEntry Entry(E ecosystem, AdvisoryRangeType type, params (K Kind, string Value)[] events) => new()
    {
        OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = ecosystem,
        Ranges = [new() { Type = type, Events = [.. events.Select(x => new OsvEvent { Kind = x.Kind, Value = x.Value })] }]
    };

    internal static AdvisoryOrdering Ordering(OsvEntry entry) => VulnerabilityEcosystems.Of(entry.Ecosystem)!.Ordering;

    private static EntryResult Evaluate(OsvEntry entry, string version) => OsvEvaluation.Evaluate(entry, version, Ordering(entry));

    private static EntryVerdict Verdict(OsvEntry entry, string version) => Evaluate(entry, version).Verdict;

    private static void AssertAffected(OsvEntry entry, string[] affected, string[] clean)
    {
        foreach (var v in affected) Assert.True(Verdict(entry, v) == EntryVerdict.Affected, $"{entry.Ecosystem} {v} should be affected");
        foreach (var v in clean) Assert.True(Verdict(entry, v) == EntryVerdict.NotAffected, $"{entry.Ecosystem} {v} should not be affected");
    }

    // Plain versions every ordering accepts.
    [Theory]
    [MemberData(nameof(Ecosystems))]
    [EcosystemGate(GateItem.RangeTypes, E.Npm, E.Cargo, E.Pypi, E.Go, E.Rubygems, E.Maven, E.Gradle, E.Nuget, E.Hex, E.Pub, E.Hackage, E.Packagist, E.GithubActions)]
    public void Ranges_fold_as_the_schema_says(E ecosystem)
    {
        foreach (var type in new[] { AdvisoryRangeType.Ecosystem, AdvisoryRangeType.Semver })
        {
            AssertAffected(Entry(ecosystem, type, (K.Introduced, "0"), (K.Fixed, "2.0.0")), ["1.0.0", "1.9.9"], ["2.0.0", "3.0.0"]);
            AssertAffected(Entry(ecosystem, type, (K.Introduced, "1.0.0"), (K.LastAffected, "2.0.0")), ["1.0.0", "2.0.0"], ["0.9.0", "2.0.1"]);
            // Several introduced events in one range, published out of order.
            AssertAffected(Entry(ecosystem, type, (K.Introduced, "3.0.0"), (K.Fixed, "1.5.0"), (K.Introduced, "1.0.0"), (K.Fixed, "3.1.0")),
                ["1.0.0", "1.4.0", "3.0.0"], ["0.1.0", "1.5.0", "2.0.0", "3.1.0"]);
            // A limit bounds every introduced event: a version must lie below one of them.
            AssertAffected(Entry(ecosystem, type, (K.Introduced, "0"), (K.Limit, "2.0.0")), ["1.0.0"], ["2.0.0", "2.1.0"]);
            AssertAffected(Entry(ecosystem, type, (K.Introduced, "0"), (K.Limit, "*")), ["1.0.0", "9.0.0"], []);
            // Equal bounds keep their published order: introduced then fixed at 1.0.0 affects nothing there.
            AssertAffected(Entry(ecosystem, type, (K.Introduced, "1.0.0"), (K.Fixed, "1.0.0")), [], ["1.0.0", "1.1.0"]);
            AssertAffected(Entry(ecosystem, type, (K.LastAffected, "1.0.0"), (K.Introduced, "1.0.0")), ["1.0.0", "1.1.0"], ["0.9.0"]);
            AssertAffected(Entry(ecosystem, type, (K.Introduced, "1.0.0"), (K.LastAffected, "1.0.0")), ["1.0.0"], ["1.1.0", "0.9.0"]);
        }
    }

    [Theory]
    [MemberData(nameof(Ecosystems))]
    [EcosystemGate(GateItem.RangeTypes, E.Npm, E.Cargo, E.Pypi, E.Go, E.Rubygems, E.Maven, E.Gradle, E.Nuget, E.Hex, E.Pub, E.Hackage, E.Packagist, E.GithubActions)]
    public void Invalid_bounds_and_versions_make_a_range_uncertain(E ecosystem)
    {
        // Maven accepts any non-blank text as a version.
        var invalid = ecosystem == E.Maven ? " " : "not a version!";
        var entry = Entry(ecosystem, AdvisoryRangeType.Ecosystem, (K.Introduced, "0"), (K.Fixed, invalid));
        Assert.Equal(new EntryResult { Verdict = EntryVerdict.Uncertain, Reason = VulnerabilityUncertainReason.AdvisoryBoundInvalid }, Evaluate(entry, "1.0.0"));
        var valid = Entry(ecosystem, AdvisoryRangeType.Ecosystem, (K.Introduced, "0"), (K.Fixed, "2.0.0"));
        Assert.Equal(new EntryResult { Verdict = EntryVerdict.Uncertain, Reason = VulnerabilityUncertainReason.InstalledVersionInvalid }, Evaluate(valid, invalid));
        // Another range that matches makes the entry affected; a listed version needs no range at all.
        var mixed = valid with { Ranges = [.. entry.Ranges, .. valid.Ranges] };
        Assert.Equal(EntryVerdict.Affected, Verdict(mixed, "1.0.0"));
        Assert.Equal(EntryVerdict.Affected, Verdict(entry with { Versions = ["1.0.0"] }, "1.0.0"));
    }

    [Fact]
    [EcosystemGate(GateItem.Adversarial, E.Npm, E.Go, E.Cargo, E.Hex)]
    public void SemVer_ranges_do_not_coerce_bounds()
    {
        // GHSA-3h52-269p-cp9r publishes introduced 13.0 in a SEMVER range; NuGet's lenient parser would accept it.
        var entry = Entry(E.Npm, AdvisoryRangeType.Semver, (K.Introduced, "13.0"), (K.Fixed, "13.5.2"));
        Assert.Equal(VulnerabilityUncertainReason.AdvisoryBoundInvalid, Evaluate(entry, "13.1.0").Reason);
        Assert.Equal(VulnerabilityUncertainReason.InstalledVersionInvalid, Evaluate(Entry(E.Go, AdvisoryRangeType.Semver,
            (K.Introduced, "0"), (K.Fixed, "1.0.0")), "v0.9").Reason);
    }

    [Theory]
    [MemberData(nameof(Ecosystems))]
    [EcosystemGate(GateItem.ListedVersions, E.Npm, E.Cargo, E.Pypi, E.Go, E.Rubygems, E.Maven, E.Gradle, E.Nuget, E.Hex, E.Pub, E.Hackage, E.Packagist, E.GithubActions)]
    public void Listed_versions_match_by_ordinal_equality(E ecosystem)
    {
        var entry = new OsvEntry { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = ecosystem, Versions = ["1.0", "weird-tag"] };
        Assert.Equal(EntryResult.Listed, Evaluate(entry, "1.0"));
        // No comparer is involved: equal versions spelled differently and strings no ordering accepts.
        Assert.Equal(EntryResult.Listed, Evaluate(entry, "weird-tag"));
        Assert.Equal(EntryVerdict.NotAffected, Verdict(entry, "1.0.0"));
        Assert.Equal(EntryVerdict.NotAffected, Verdict(entry, "1.0 "));
        // Only Go versions also match without their leading 'v', which Go advisory lists mostly omit.
        Assert.Equal(ecosystem == E.Go ? EntryVerdict.Affected : EntryVerdict.NotAffected, Verdict(entry, "v1.0"));
    }

    // PEP 440 ignores a local label in matching: torch 2.9.1+cpu is 2.9.1 against bounds and listed versions that name no label.
    [Fact]
    [EcosystemGate(GateItem.Adversarial, E.Pypi)]
    public void Pypi_local_labels_are_ignored_unless_the_advisory_names_one()
    {
        var range = AdvisoryRangeType.Ecosystem;
        AssertAffected(Entry(E.Pypi, range, (K.Introduced, "0"), (K.LastAffected, "2.9.1")), ["2.9.1", "2.9.1+cpu"], ["2.9.2+cpu"]);
        AssertAffected(Entry(E.Pypi, range, (K.Introduced, "2.9.1"), (K.Fixed, "2.9.2")), ["2.9.1+cpu"], ["2.9.0+cpu", "2.9.2+cpu"]);
        AssertAffected(Entry(E.Pypi, range, (K.Introduced, "0"), (K.Limit, "2.9.1")), ["2.9.0+cpu"], ["2.9.1+cpu"]);
        AssertAffected(Entry(E.Pypi, range, (K.Introduced, "0"), (K.Fixed, "2.9.1+patched")), ["2.9.1", "2.9.1+cpu"], ["2.9.1+patched", "2.9.2"]);
        var listed = new OsvEntry { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Pypi, Versions = ["2.9.1", "3.0.0+cpu"] };
        Assert.Equal(EntryResult.Listed, Evaluate(listed, "2.9.1+cpu"));
        Assert.Equal(EntryResult.Listed, Evaluate(listed, "3.0.0+cpu"));
        foreach (var clean in new[] { "3.0.0", "3.0.0+cu128", "2.9.1.0+cpu" }) Assert.Equal(EntryVerdict.NotAffected, Verdict(listed, clean));
        // Text that is not a version keeps its +.
        Assert.Equal(EntryVerdict.NotAffected, Verdict(listed with { Versions = ["1.0"] }, "1.0+"));
    }

    [Fact]
    [EcosystemGate(GateItem.IdentityRules, E.Packagist)]
    public void Packagist_listed_tags_match_installed_versions_without_v()
    {
        // composer.lock versions lose a tag's 'v'; OSV lists Packagist versions as tagged, often with it.
        var entry = new OsvEntry { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Packagist, Versions = ["v3.1.0", "2.4.5-p1"] };
        Assert.Equal(EntryResult.Listed, Evaluate(entry, "3.1.0"));
        Assert.Equal(EntryResult.Listed, Evaluate(entry, "2.4.5-p1"));
        Assert.Equal(EntryVerdict.NotAffected, Verdict(entry, "3.1"));
    }

    [Fact]
    [EcosystemGate(GateItem.IdentityRules, E.Go)]
    public void Go_listed_versions_match_with_or_without_v()
    {
        var entry = new OsvEntry { OsvId = "TEST-1", AffectedOrdinal = 0, Ecosystem = E.Go, Versions = ["1.0.2", "v1.1.0"] };
        Assert.Equal(EntryResult.Listed, Evaluate(entry, "v1.0.2"));
        Assert.Equal(EntryResult.Listed, Evaluate(entry, "v1.1.0"));
        Assert.Equal(EntryVerdict.NotAffected, Verdict(entry, "vv1.0.2"));
        Assert.Equal(EntryVerdict.NotAffected, Verdict(entry, "1.1.0"));
    }

    [Fact]
    [EcosystemGate(GateItem.RangeTypes, E.Npm, E.Cargo, E.Pypi, E.Go, E.Rubygems, E.Maven, E.Gradle, E.Nuget, E.Hex, E.Pub, E.Hackage, E.Packagist, E.GithubActions)]
    public void Git_ranges_are_never_compared()
    {
        var git = Entry(E.Pypi, AdvisoryRangeType.Git, (K.Introduced, "0"), (K.Fixed, "91becae76101cf87ce8cbfabe3af2622fc328fe5")) with { Versions = ["1.2"] };
        Assert.Equal(EntryResult.Listed, Evaluate(git, "1.2"));
        Assert.Equal(EntryVerdict.NotEvaluable, Verdict(git, "1.1"));
        // Beside an ECOSYSTEM range the Git range is skipped.
        var both = git with { Ranges = [.. git.Ranges, new() { Type = AdvisoryRangeType.Ecosystem, Events = [new() { Kind = K.Introduced, Value = "0" }, new() { Kind = K.Fixed, Value = "1.0" }] }] };
        Assert.Equal(EntryVerdict.Affected, Verdict(both, "0.9"));
        Assert.Equal(EntryVerdict.NotAffected, Verdict(both, "1.1"));
        Assert.Equal(EntryVerdict.NotAffected, Verdict(git with { Ranges = [] }, "1.1"));
    }
}
