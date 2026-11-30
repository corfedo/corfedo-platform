using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Versioning;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Versioning;

[Trait("Category", "Unit")]
public sealed class VersionSchemeTests
{
    private static VersionScheme Scheme(E ecosystem) => VulnerabilityEcosystems.Of(ecosystem)!.Ordering.Ecosystem;

    // Each list is in strictly ascending order.
    private static void AssertAscending(VersionScheme scheme, params string[] versions)
    {
        for (var i = 0; i < versions.Length; i++)
        {
            for (var j = 0; j < versions.Length; j++)
            {
                Assert.True(scheme.TryCompare(versions[i], versions[j], out var sign), $"{versions[i]} / {versions[j]}");
                Assert.True(Math.Sign(i.CompareTo(j)) == sign, $"{scheme.Name}: {versions[i]} vs {versions[j]} gave {sign}");
            }
        }
    }

    private static void AssertEqual(VersionScheme scheme, string x, string y)
    {
        Assert.True(scheme.TryCompare(x, y, out var sign), $"{x} / {y}");
        Assert.True(sign == 0, $"{scheme.Name}: {x} vs {y} gave {sign}");
    }

    [Fact]
    [EcosystemGate(GateItem.ConcreteVersions, E.Npm, E.Cargo, E.Hex, E.Pub)]
    [EcosystemGate(GateItem.Adversarial, E.Npm, E.Cargo, E.Hex, E.Pub)]
    public void SemVer_follows_precedence_rules_strictly()
    {
        var semver = VersionSchemes.SemVer;
        // SemVer §11 example, then ASCII order of prerelease identifiers and numeric below alphanumeric.
        AssertAscending(semver, "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1",
            "1.0.0", "1.0.1", "1.1.0", "2.0.0", "10.0.0", "99999999999999999999.0.0");
        AssertAscending(semver, "6.0.0-RC", "6.0.0-beta");
        AssertAscending(semver, "1.0.0-1", "1.0.0-a", "1.0.0-a.1");
        AssertEqual(semver, "1.0.0+build.1", "1.0.0+other");
        AssertEqual(semver, "1.0.0-beta+x", "1.0.0-beta");
        foreach (var e in new[] { E.Npm, E.Cargo, E.Hex, E.Pub }) Assert.Same(semver, Scheme(e));
        foreach (var invalid in new[] { "1.0", "13.0", "1.0.0.0", "01.0.0", "1.00.0", "1.0.0-01", "1.0.0-", "1.0.0+", "v1.0.0", "1.0.0-a..b", " 1.0.0", "" })
            Assert.Null(semver.Parse(invalid));
    }

    [Fact]
    [EcosystemGate(GateItem.ConcreteVersions, E.Go)]
    [EcosystemGate(GateItem.Adversarial, E.Go)]
    public void Go_versions_lose_one_leading_v()
    {
        var go = Scheme(E.Go);
        Assert.Same(go, VulnerabilityEcosystems.Of(E.Go)!.Ordering.For(AdvisoryRangeType.Semver));
        AssertAscending(go, "v0.0.0-20191109021931-daa7c04131f5", "0.0.1", "v1.5.0", "1.6.0");
        AssertEqual(go, "v2.0.0+incompatible", "2.0.0");
        foreach (var invalid in new[] { "vv1.0.0", "v1.0", "19.03.0", "V1.0.0" }) Assert.Null(go.Parse(invalid));
    }

    [Fact]
    [EcosystemGate(GateItem.ConcreteVersions, E.Pypi)]
    [EcosystemGate(GateItem.Adversarial, E.Pypi)]
    public void Pep440_orders_like_packaging_with_unbounded_numbers()
    {
        var pep = Scheme(E.Pypi);
        AssertAscending(pep, "1.0.dev1", "1.0a1.dev1", "1.0a1", "1.0b1", "1.0rc1", "1.0", "1.0+abc", "1.0+1", "1.0+1.2", "1.0.post1.dev1", "1.0.post1",
            "1.1", "1!0.1");
        AssertEqual(pep, "1.0", "1.0.0");
        AssertEqual(pep, "1.0RC1", "1.0rc1");
        AssertEqual(pep, "1.0-1", "1.0.post1");
        AssertEqual(pep, "1.0alpha2", "1.0a2");
        AssertEqual(pep, "v1.0", "1.0");
        AssertAscending(pep, "0.8.0.dev1", "0.8.0.dev20190526135708", "0.8.0");
        AssertAscending(pep, "1.0.0.0.0.0.99999999999999999999999", "1.0.0.0.0.1");
        foreach (var invalid in new[] { "0.1-bulbasaur", "1.0.x", "", "1.0+", "1..0" }) Assert.Null(pep.Parse(invalid));
    }

    // Ordering keeps a local label; matching a candidate against a bound without one ignores the candidate's.
    [Fact]
    [EcosystemGate(GateItem.Adversarial, E.Pypi)]
    public void Pep440_candidates_match_bounds_without_their_local_label()
    {
        var pep = Scheme(E.Pypi);
        int Candidate(string candidate, string bound) => Math.Sign(pep.CompareCandidate(pep.Parse(candidate)!, pep.Parse(bound)!));
        Assert.Equal(0, Candidate("2.9.1+cpu", "2.9.1"));
        Assert.Equal(-1, Candidate("2.9.1+cpu", "2.9.2"));
        Assert.Equal(1, Candidate("2.9.1+cpu", "2.9.1rc1"));
        Assert.Equal(0, Candidate("2.9.1+cpu", "2.9.1+cpu"));
        Assert.Equal(1, Candidate("2.9.1+cu128", "2.9.1+cpu"));
        Assert.Equal(-1, Candidate("2.9.1", "2.9.1+cpu"));
        Assert.Equal(1, Math.Sign(pep.Compare(pep.Parse("2.9.1+cpu")!, pep.Parse("2.9.1")!)));
        Assert.Equal("2.9.1", pep.Unlabelled("2.9.1+cpu"));
        Assert.Equal("2.9.1", pep.Unlabelled("2.9.1"));
        // Text that is not a version keeps its +.
        Assert.Equal("1.0+", pep.Unlabelled("1.0+"));
    }

    [Fact]
    [EcosystemGate(GateItem.ConcreteVersions, E.Maven, E.Gradle)]
    [EcosystemGate(GateItem.Adversarial, E.Maven, E.Gradle)]
    public void Maven_orders_qualifiers_like_ComparableVersion()
    {
        var maven = Scheme(E.Maven);
        AssertAscending(maven, "1.0-alpha-1", "1.0-beta", "1.0-milestone-1", "1.0-rc1", "1.0-SNAPSHOT", "1.0", "1.0-sp", "1.0-xyz", "1.0.1", "1.1");
        AssertAscending(maven, "1.0.RC1", "1.0");
        AssertAscending(maven, "2.0-beta9", "2.0-rc1", "2.0", "2.3.1", "2.4", "2.12.2", "2.13.0");
        AssertEqual(maven, "1", "1.0.0");
        AssertEqual(maven, "1.0-ga", "1.0");
        AssertEqual(maven, "1.0-final", "1.0");
        AssertEqual(maven, "1.0-cr1", "1.0-rc1");
        AssertEqual(maven, "1.0-a1", "1.0-alpha-1");
        AssertAscending(maven, "2.0.0.9", "2.0.0.99999999999999999999");
        // A qualifier after a dot opens a sublist as after a dash; a sublist compares with an absent item as a whole.
        AssertEqual(maven, "1.0.0.RC1", "1.0.0-RC1");
        AssertEqual(maven, "1.0.alpha", "1.0-alpha");
        AssertAscending(maven, "1.0.0.X1", "1.0.0-X2");
        AssertAscending(maven, "6.0.beta16", "6.0.0beta17");
        AssertAscending(maven, "2.2.10.RELEASE", "2.2.10.RELEASE0.5");
        AssertAscending(maven, "1-0.alpha", "1", "1-0.sp");
        Assert.Null(maven.Parse(""));
        Assert.Null(maven.Parse("  "));
    }

    [Fact]
    [EcosystemGate(GateItem.ConcreteVersions, E.Rubygems)]
    [EcosystemGate(GateItem.Adversarial, E.Rubygems)]
    public void RubyGems_orders_like_Gem_Version()
    {
        var gem = Scheme(E.Rubygems);
        AssertAscending(gem, "1.0.a", "1.0.b1", "1.0.0.pre", "1.0", "1.0.1", "1.6.2.rc1", "1.6.2", "1.6.7", "1.6.7.1", "1.10");
        AssertEqual(gem, "1.0-beta", "1.0.pre.beta");
        AssertEqual(gem, "1.0.0", "1");
        AssertEqual(gem, "1.0.a.0", "1.0.a");
        AssertEqual(gem, "1.a", "1.0.a");
        AssertAscending(gem, "1.0.B", "1.0.a");
        foreach (var invalid in new[] { "a1.0", "", "1..0", "1.0 2" }) Assert.Null(gem.Parse(invalid));
    }

    [Fact]
    [EcosystemGate(GateItem.ConcreteVersions, E.Nuget)]
    [EcosystemGate(GateItem.Adversarial, E.Nuget)]
    public void NuGet_uses_NuGets_own_rules()
    {
        var nuget = Scheme(E.Nuget);
        // Prerelease labels compare case-insensitively in NuGet, unlike SemVer.
        AssertAscending(nuget, "1.0.0-alpha.2", "1.0.0-alpha.10", "1.0.0-beta", "1.0.0-RC", "1.0.0", "1.0.0.1", "4.2.0");
        AssertEqual(nuget, "1.0", "1.0.0");
        AssertEqual(nuget, "1.0.0+a", "1.0.0");
        Assert.Null(nuget.Parse("abc"));
        Assert.NotSame(VersionSchemes.SemVer, nuget);
        Assert.Same(VersionSchemes.SemVer, VulnerabilityEcosystems.Of(E.Nuget)!.Ordering.For(AdvisoryRangeType.Semver));
    }

    [Fact]
    [EcosystemGate(GateItem.ConcreteVersions, E.Packagist)]
    [EcosystemGate(GateItem.Adversarial, E.Packagist)]
    public void Composer_versions_normalize_and_compare_like_composer_semver()
    {
        var composer = Scheme(E.Packagist);
        // version_compare after normalization: dev < alpha < beta < RC < release < patch; a number after a modifier counts.
        AssertAscending(composer, "1.0.0-dev", "1.0.0-alpha", "1.0.0-a2", "1.0.0-beta.1", "1.0.0-beta.10", "1.0.0-RC1", "1.0.0",
            "1.0.0-p1", "1.0.0-patch2", "1.0.1", "1.10", "9.0.0RC1", "9.0.0");
        AssertEqual(composer, "v2.4.5-p1", "2.4.5.0-patch1");
        AssertEqual(composer, "1.2", "1.2.0.0");
        AssertEqual(composer, "1.02", "1.2");
        AssertEqual(composer, "4.3beta2", "4.3.0-BETA2");
        AssertEqual(composer, "1.0.0+build.7", "1.0.0");
        AssertEqual(composer, "1.0.0-stable", "1.0.0");
        AssertEqual(composer, "1.0.0@beta", "1.0.0");
        Assert.Equal("2010.01.02", ComposerVersion.Parse("2010-01-02")!.Normalized);
        Assert.Equal("2.4.5.0-patch1", ComposerVersion.Parse("2.4.5-p1")!.Normalized);
        Assert.Equal("1.35.0.0-RC0", ComposerVersion.Parse("1.35.0-rc.0")!.Normalized);
        Assert.Equal("123456.0", ComposerVersion.Parse("123456.0")!.Normalized);
        // Branches are valid Composer constraints but no release; the rest composer/semver rejects.
        foreach (var invalid in new[] { "dev-main", "master", "1.x-dev", "1.3.0r1", "6.0.0-GM", "1.0.0.0.0", "", "abc" })
            Assert.Null(composer.Parse(invalid));
        Assert.Same(VersionSchemes.SemVer, VulnerabilityEcosystems.Of(E.Packagist)!.Ordering.For(AdvisoryRangeType.Semver));
    }

    [Fact]
    [EcosystemGate(GateItem.ConcreteVersions, E.Hackage)]
    [EcosystemGate(GateItem.Adversarial, E.Hackage)]
    public void Hackage_versions_compare_as_lists()
    {
        var pvp = Scheme(E.Hackage);
        AssertAscending(pvp, "0.4.0.0", "1.0", "1.0.0", "1.9", "1.10", "2.0.1.0");
        AssertEqual(pvp, "1.02", "1.2");
        foreach (var invalid in new[] { "1.0a", "", "1..0", "-1" }) Assert.Null(pvp.Parse(invalid));
    }

    [Fact]
    [EcosystemGate(GateItem.ConcreteVersions, E.GithubActions)]
    [EcosystemGate(GateItem.Adversarial, E.GithubActions)]
    public void GitHub_Actions_release_numbers_fill_missing_components()
    {
        var actions = Scheme(E.GithubActions);
        AssertEqual(actions, "41", "41.0.0");
        AssertAscending(actions, "1.0.0-beta", "1", "1.0.1", "17", "45.9.9", "46", "46.0.1");
        foreach (var invalid in new[] { "v1", "main", "", "1.x", "1.0.0-01" }) Assert.Null(actions.Parse(invalid));
        Assert.Equal("45.0.0", ActionReleaseVersion.FromTag("v45.0.0"));
        Assert.Equal("v45", ActionReleaseVersion.FromTag("vv45"));
        Assert.Equal(ActionTagForm.Release, ActionReleaseVersion.Classify("v2.9.0"));
        Assert.Equal(ActionTagForm.Release, ActionReleaseVersion.Classify("v2.9.0-rc.1"));
        Assert.Equal(ActionTagForm.Moving, ActionReleaseVersion.Classify("v4"));
        Assert.Equal(ActionTagForm.Moving, ActionReleaseVersion.Classify("v4.1"));
        foreach (var other in new[] { "main", "stable", "v4-beta", "a1b2c3d", "releases/v2" })
            Assert.Equal(ActionTagForm.Other, ActionReleaseVersion.Classify(other));
    }

    [Fact]
    public void Git_ranges_have_no_ordering_and_Swift_is_not_supported()
    {
        foreach (var rules in VulnerabilityEcosystems.Supported.Values) Assert.Null(rules.Ordering.For(AdvisoryRangeType.Git));
        Assert.Null(VulnerabilityEcosystems.Of(E.Swift));
        Assert.Equal(E.Maven, VulnerabilityEcosystems.Of(E.Gradle)!.Advisory);
    }
}
