using System.Reflection;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Advisories;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Versioning;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Intelligence.Tests.Advisories;
using Corfedo.Intelligence.Vulnerabilities.Analysis;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;
using D = Corfedo.Data.Entities.Intelligence.VulnerabilityDetection;

namespace Corfedo.Intelligence.Tests.Vulnerabilities;

[Trait("Category", "Unit")]
public sealed class EcosystemGateTests
{
    [Fact]
    public void Every_supported_ecosystem_has_every_gate_test()
    {
        var covered = typeof(EcosystemGateTests).Assembly.GetTypes().SelectMany(x => x.GetMethods())
            .SelectMany(x => x.GetCustomAttributes<EcosystemGateAttribute>())
            .SelectMany(x => x.Ecosystems.Select(e => (e, x.Item))).ToHashSet();
        var missing = VulnerabilityEcosystems.Supported.Keys.SelectMany(e => Enum.GetValues<GateItem>().Where(item => !covered.Contains((e, item))).Select(item => $"{e} {item}"))
            .ToArray();
        Assert.True(missing.Length == 0, "Supported without gate tests: " + string.Join(", ", missing));
    }

    private static IReadOnlyList<CandidateEntry> Candidates(string osvId, E ecosystem, string canonicalName, long groupId = 1)
    {
        var advisory = OsvRecords.Evaluate(osvId, OsvFixtures.Recorded(osvId)).Advisory!;
        return [.. OsvEvaluation.Entries(advisory.Affected.Where(x => x.Ecosystem == ecosystem && x.CanonicalName == canonicalName && x.EcosystemSuffix is null),
            advisory.Ranges, advisory.Events).Select(x => new CandidateEntry { GroupId = groupId, Entry = x })];
    }

    private static VulnerabilitySubject Subject(E ecosystem, string name, string subject, VulnerabilityOrigin origin = VulnerabilityOrigin.Installed,
        string? repository = null)
    {
        var advisory = VulnerabilityEcosystems.Of(ecosystem)!.Advisory;
        var canonical = PackageEcosystems.CanonicalName(advisory, name);
        return new()
        {
            Ecosystem = ecosystem, CanonicalName = canonical, PackageName = name, ManifestPath = "lock", Origin = origin, Subject = subject,
            Keys = repository is null ? [canonical] : [canonical, PackageEcosystems.CanonicalName(advisory, repository)],
            Constraint = origin == VulnerabilityOrigin.ActionTag && ActionReleaseVersion.Classify(subject) == ActionTagForm.Moving
                ? DeclaredConstraint.ActionSeries(ActionReleaseVersion.FromTag(subject)) : null
        };
    }

    // Each case: the subject's verdict for the group, with the match kind of an affected or uncertain result.
    private static void AssertVerdicts(string osvId, E advisoryEcosystem, string canonicalName, E ecosystem, string name,
        params (string Subject, D? Detection, VulnerabilityMatchKind? Kind)[] cases)
    {
        var candidates = Candidates(osvId, advisoryEcosystem, canonicalName);
        Assert.NotEmpty(candidates);
        foreach (var (subject, detection, kind) in cases)
        {
            var origin = ecosystem == E.GithubActions ? VulnerabilityOrigin.ActionTag : VulnerabilityOrigin.Installed;
            var result = new VulnerabilityMatcher().Match(Subject(ecosystem, name, subject, origin), candidates).Groups.SingleOrDefault();
            Assert.True((result?.Detection, result?.MatchKind) == (detection, kind),
                $"{osvId} {name} {subject}: expected {detection} {kind}, got {result?.Detection} {result?.MatchKind}");
        }
    }

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Npm)]
    public void Recorded_npm_lodash() => AssertVerdicts("GHSA-35jh-r3h4-6jhm", E.Npm, "lodash", E.Npm, "lodash",
        ("4.17.20", D.Affected, VulnerabilityMatchKind.Range), ("4.17.21", null, null), ("4.17.21-beta", D.Affected, VulnerabilityMatchKind.Range),
        ("not-semver", D.Uncertain, VulnerabilityMatchKind.Range));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Npm)]
    public void Recorded_npm_last_affected() => AssertVerdicts("GHSA-35jh-r3h4-6jhm", E.Npm, "lodash.template", E.Npm, "lodash.template",
        ("4.5.0", D.Affected, VulnerabilityMatchKind.Range), ("4.5.1", null, null));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Cargo)]
    public void Recorded_crates_io_openssl() => AssertVerdicts("RUSTSEC-2016-0001", E.Cargo, "openssl", E.Cargo, "openssl",
        ("0.8.3", D.Affected, VulnerabilityMatchKind.Range), ("0.9.0", null, null), ("0.0.1-alpha", D.Affected, VulnerabilityMatchKind.Range));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Pypi)]
    public void Recorded_pypi_beaker() => AssertVerdicts("PYSEC-2012-1", E.Pypi, "beaker", E.Pypi, "Beaker",
        ("1.6.4", D.Affected, VulnerabilityMatchKind.ListedVersion), ("1.6.4.1", D.Affected, VulnerabilityMatchKind.Range), ("1.6.5.post1", null, null),
        ("1.7", null, null));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Go)]
    public void Recorded_go_gin() => AssertVerdicts("GO-2020-0001", E.Go, "github.com/gin-gonic/gin", E.Go, "github.com/gin-gonic/gin",
        ("v1.5.0", D.Affected, VulnerabilityMatchKind.Range), ("v1.6.0", null, null), ("v0.0.0-20190301021747-ccb9e902956d", D.Affected, VulnerabilityMatchKind.Range));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Rubygems)]
    public void Recorded_rubygems_nokogiri() => AssertVerdicts("GHSA-xjqg-9jvg-fgx2", E.Rubygems, "nokogiri", E.Rubygems, "nokogiri",
        ("1.6.7", D.Affected, VulnerabilityMatchKind.ListedVersion), ("1.6.6.5", D.Affected, VulnerabilityMatchKind.Range), ("1.6.7.1", null, null),
        ("1.6.2.rc1", D.Affected, VulnerabilityMatchKind.ListedVersion), ("1.5.9", null, null));

    // The range starts at the 3.11 release; the listed beta and release candidates, tagged with a 'v', lie below it.
    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Packagist)]
    public void Recorded_packagist_moodle() => AssertVerdicts("GHSA-786g-xv8v-9h93", E.Packagist, "moodle/moodle", E.Packagist, "moodle/moodle",
        ("3.11.0", D.Affected, VulnerabilityMatchKind.ListedVersion), ("3.11.0-rc1", D.Affected, VulnerabilityMatchKind.ListedVersion),
        ("3.11.0.1", D.Affected, VulnerabilityMatchKind.Range), ("3.11.0-rc3", null, null), ("3.11.1", null, null), ("3.10.5", null, null));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Maven)]
    public void Recorded_maven_log4j() => AssertVerdicts("GHSA-jfh8-c2jp-5v3q", E.Maven, "org.apache.logging.log4j:log4j-core", E.Maven,
        "org.apache.logging.log4j:log4j-core", ("2.14.1", D.Affected, VulnerabilityMatchKind.ListedVersion), ("2.14.2", D.Affected, VulnerabilityMatchKind.Range),
        ("2.15.0", null, null), ("2.12.2", null, null), ("2.0-beta9", D.Affected, VulnerabilityMatchKind.ListedVersion), ("2.3.1", null, null), ("1.2.17", null, null));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Gradle)]
    public void Recorded_gradle_lockfile_log4j() => AssertVerdicts("GHSA-jfh8-c2jp-5v3q", E.Maven, "org.apache.logging.log4j:log4j-core", E.Gradle,
        "org.apache.logging.log4j:log4j-core", ("2.14.1", D.Affected, VulnerabilityMatchKind.ListedVersion), ("2.17.1", null, null));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Nuget)]
    public void Recorded_nuget_steeltoe() => AssertVerdicts("GHSA-227r-jm2g-7cp4", E.Nuget, "steeltoe.management.endpoint", E.Nuget,
        "Steeltoe.Management.Endpoint", ("4.1.0", D.Affected, VulnerabilityMatchKind.ListedVersion), ("4.1.1", D.Affected, VulnerabilityMatchKind.Range),
        ("4.2.0", null, null), ("4.0.0-RC1", D.Affected, VulnerabilityMatchKind.Range));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Hex)]
    public void Recorded_hex_ash() => AssertVerdicts("EEF-CVE-2025-48044", E.Hex, "ash", E.Hex, "ash",
        ("3.7.0", D.Affected, VulnerabilityMatchKind.ListedVersion), ("3.6.4", D.Affected, VulnerabilityMatchKind.Range), ("3.7.1", null, null),
        ("3.6.2", null, null));

    // pub orders build metadata, which SemVer precedence ignores: 0.3.5 is listed although the range would exclude it.
    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Pub)]
    public void Recorded_pub_jose() => AssertVerdicts("GHSA-vm9r-h74p-hg97", E.Pub, "jose", E.Pub, "jose",
        ("0.3.5", D.Affected, VulnerabilityMatchKind.ListedVersion), ("0.3.4+1", D.Affected, VulnerabilityMatchKind.Range), ("0.3.5+1", null, null),
        ("0.3.6", null, null));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.Hackage)]
    public void Recorded_hackage_aeson() => AssertVerdicts("HSEC-2023-0001", E.Hackage, "aeson", E.Hackage, "aeson",
        ("1.5.6.0", D.Affected, VulnerabilityMatchKind.ListedVersion), ("1.5.6.99", D.Affected, VulnerabilityMatchKind.Range), ("2.0.1.0", null, null),
        ("0.3.9", null, null));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.GithubActions)]
    public void Recorded_github_actions_changed_files() => AssertVerdicts("GHSA-mrrh-fwg8-r2c3", E.GithubActions, "tj-actions/changed-files",
        E.GithubActions, "tj-actions/changed-files", ("v45.0.0", D.Affected, VulnerabilityMatchKind.ActionReleaseTag), ("v46.0.1", null, null),
        ("v45", D.Uncertain, VulnerabilityMatchKind.ActionMovingTag), ("v46", D.Uncertain, VulnerabilityMatchKind.ActionMovingTag), ("v47", null, null));

    [Fact]
    [EcosystemGate(GateItem.RecordedFixtures, E.GithubActions)]
    public void Recorded_github_actions_listed_major() => AssertVerdicts("GHSA-qmg3-hpqr-gqvc", E.GithubActions, "reviewdog/action-setup",
        E.GithubActions, "reviewdog/action-setup", ("v1", D.Uncertain, VulnerabilityMatchKind.ActionMovingTag), ("v1.0.0", null, null), ("v2", null, null));

    [Theory]
    [InlineData("1", "v1"), InlineData("1", "1"), InlineData("v1", "v1"), InlineData("v1", "1")]
    [InlineData("1.2.3", "v1.2.3"), InlineData("1.2.3", "1.2.3"), InlineData("v1.2.3", "v1.2.3"), InlineData("v1.2.3", "1.2.3")]
    public void Action_tags_match_listed_versions_with_one_leading_v_removed_on_both_sides(string listed, string tag)
    {
        CandidateEntry[] candidates = [new() { GroupId = 1, Entry = new() { OsvId = "GHSA-test", AffectedOrdinal = 0, Ecosystem = E.GithubActions, Versions = [listed] } }];
        var kind = ActionReleaseVersion.Classify(tag) == ActionTagForm.Release ? VulnerabilityMatchKind.ActionReleaseTag : VulnerabilityMatchKind.ActionMovingTag;
        var match = new VulnerabilityMatcher().Match(Subject(E.GithubActions, "owner/action", tag, VulnerabilityOrigin.ActionTag), candidates).Groups.Single();
        Assert.Equal((kind == VulnerabilityMatchKind.ActionReleaseTag ? D.Affected : D.Uncertain, kind), (match.Detection, match.MatchKind));
        Assert.Empty(new VulnerabilityMatcher().Match(Subject(E.GithubActions, "owner/action", tag.Replace('1', '2'), VulnerabilityOrigin.ActionTag),
            candidates).Groups);
    }

    [Fact]
    public void Subdirectory_actions_match_advisories_on_their_repository()
    {
        var candidates = Candidates("GHSA-mrrh-fwg8-r2c3", E.GithubActions, "tj-actions/changed-files");
        var subject = Subject(E.GithubActions, "tj-actions/changed-files/sub", "v45.0.0", VulnerabilityOrigin.ActionTag, "tj-actions/changed-files");
        Assert.Contains("tj-actions/changed-files", subject.Keys);
        Assert.Equal(D.Affected, new VulnerabilityMatcher().Match(subject, candidates).Groups.Single().Detection);
    }

    // A declared version's verdict: detection, match kind and uncertain reason, or nothing without a finding.
    private static (D, VulnerabilityMatchKind, VulnerabilityUncertainReason?)? Declared(IReadOnlyList<CandidateEntry> candidates, E ecosystem, string name,
        string version, bool @fixed)
    {
        var declared = Subject(ecosystem, name, version, VulnerabilityOrigin.Declared) with { Fixed = @fixed };
        return new VulnerabilityMatcher().Match(declared, candidates).Groups.SingleOrDefault() is { } g ? (g.Detection, g.MatchKind, g.Reason) : null;
    }

    // A version the build must use is affected; any other declared version in an advisory range is uncertain, and one outside every
    // range has no finding.
    [Theory]
    [InlineData(E.Maven, "org.apache.logging.log4j:log4j-core", "GHSA-jfh8-c2jp-5v3q", "org.apache.logging.log4j:log4j-core", "2.14.1", "2.17.1")]
    [InlineData(E.Gradle, "org.apache.logging.log4j:log4j-core", "GHSA-jfh8-c2jp-5v3q", "org.apache.logging.log4j:log4j-core", "2.14.1", "2.12.2")]
    [InlineData(E.Nuget, "Steeltoe.Management.Endpoint", "GHSA-227r-jm2g-7cp4", "steeltoe.management.endpoint", "4.1.0", "4.2.0")]
    [InlineData(E.Go, "github.com/gin-gonic/gin", "GO-2020-0001", "github.com/gin-gonic/gin", "v1.5.0", "v1.6.0")]
    public void A_fixed_declared_version_is_affected_and_any_other_affected_one_is_uncertain(E ecosystem, string name, string osvId, string canonical,
        string affected, string unaffected)
    {
        var candidates = Candidates(osvId, VulnerabilityEcosystems.Of(ecosystem)!.Advisory, canonical);
        Assert.Equal((D.Affected, VulnerabilityMatchKind.DeclaredVersion, null), Declared(candidates, ecosystem, name, affected, @fixed: true));
        Assert.Equal((D.Uncertain, VulnerabilityMatchKind.DeclaredVersion, VulnerabilityUncertainReason.DeclaredVersion),
            Declared(candidates, ecosystem, name, affected, @fixed: false));
        Assert.Null(Declared(candidates, ecosystem, name, unaffected, @fixed: true));
        Assert.Null(Declared(candidates, ecosystem, name, unaffected, @fixed: false));
    }

    [Fact]
    public void Groups_are_affected_when_any_entry_matches_and_keep_every_matched_entry()
    {
        var log4j = Candidates("GHSA-jfh8-c2jp-5v3q", E.Maven, "org.apache.logging.log4j:log4j-core");
        var other = log4j.Select(x => x with { GroupId = 2, Entry = x.Entry with { OsvId = "CVE-COPY" } });
        var match = new VulnerabilityMatcher().Match(Subject(E.Maven, "org.apache.logging.log4j:log4j-core", "2.14.1"), [.. log4j, .. other]);
        Assert.Equal([1L, 2L], match.Groups.Select(x => x.GroupId));
        Assert.All(match.Groups, x => Assert.Equal(("CVE-COPY" == x.Entries[0].OsvId ? "CVE-COPY" : "GHSA-jfh8-c2jp-5v3q", 0),
            (x.Entries[0].OsvId, x.Entries[0].AffectedOrdinal)));
        // An uncertain entry beside an affected one: the group is affected and only the affected entry is kept.
        var invalid = new CandidateEntry { GroupId = 1, Entry = new() { OsvId = "ZZZ-1", AffectedOrdinal = 0, Ecosystem = E.Maven,
            Ranges = [new() { Type = AdvisoryRangeType.Semver, Events = [new() { Kind = AdvisoryEventKind.Introduced, Value = "0" }, new() { Kind = AdvisoryEventKind.Fixed, Value = "x" }] }] } };
        var mixed = new VulnerabilityMatcher().Match(Subject(E.Maven, "org.apache.logging.log4j:log4j-core", "2.14.1"), [.. log4j, invalid]).Groups.Single();
        Assert.Equal((D.Affected, 1), (mixed.Detection, mixed.Entries.Count));
        // A comparable entry decides the group: the invalid bound does not make it uncertain.
        Assert.Empty(new VulnerabilityMatcher().Match(Subject(E.Maven, "org.apache.logging.log4j:log4j-core", "2.15.0"), [.. log4j, invalid]).Groups);
    }
}
