using System.Text.Json.Nodes;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Intelligence.Tests.Advisories;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Intelligence.Tests.Dependencies.DependencyReadEvidence;
using CE = Corfedo.Contracts.Dependencies.DependencyEcosystem;
using D = Corfedo.Data.Entities.Intelligence;
using DependencyFileKind = Corfedo.Data.Entities.Intelligence.DependencyFileKind;
using DependencyReferenceKind = Corfedo.Data.Entities.Intelligence.DependencyReferenceKind;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Vulnerabilities;

[Trait("Category", "Integration")]
public sealed class DeclaredRangeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One group affects whole, part and clear below the given fixes; another affects pyw below 2.0.
    private static JsonObject Ranges(string modified, string whole, string part, string? withdrawn = null) =>
        OsvFixtures.Record("GHSA-rang-rang-rang", modified, withdrawn: withdrawn, affected: new JsonArray(
            Fixed("npm", "whole", whole), Fixed("npm", "part", part), Fixed("npm", "clear", "1.0.0")));

    private static JsonObject Python(string modified, string? withdrawn = null) =>
        OsvFixtures.Record("PYSEC-2026-1", modified, withdrawn: withdrawn, affected: new JsonArray(Fixed("PyPI", "pyw", "2.0")));

    private static JsonObject Fixed(string ecosystem, string package, string fixedVersion) => new()
    {
        ["package"] = new JsonObject { ["ecosystem"] = ecosystem, ["name"] = package },
        ["ranges"] = new JsonArray(new JsonObject
        {
            ["type"] = ecosystem == "npm" ? "SEMVER" : "ECOSYSTEM",
            ["events"] = new JsonArray(new JsonObject { ["introduced"] = "0" }, new JsonObject { ["fixed"] = fixedVersion })
        })
    };

    // web/package.json declares whole ^4.1.0, part and clear ^1.0.0; requirements.txt declares pyw >=1.0,<2 under a marker.
    private static Corfedo.Intelligence.Dependencies.DependencyProjectionOutput Evidence(string part, bool python = true)
    {
        var evidence = new EvidenceBuilder();
        var web = evidence.File("web/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(web, "whole", "^4.1.0", DependencyReferenceKind.Range);
        evidence.Requirement(web, "part", part, DependencyReferenceKind.Range);
        evidence.Requirement(web, "clear", "^1.0.0", DependencyReferenceKind.Range);
        if (python)
            evidence.Requirement(evidence.File("requirements.txt", E.Pypi, DependencyFileKind.Manifest, "requirements-txt"), "pyw", ">=1.0,<2",
                DependencyReferenceKind.Range, condition: "python_version < \"3.9\"");
        return evidence.Output();
    }

    private static async Task<(string Name, string Range)[]> OverlapsAsync(VulnerabilityHarness h)
    {
        await using var db = h.TenantDb();
        return [.. (await db.VulnerabilityRangeOverlaps.AsNoTracking().Select(x => new { x.CanonicalName, x.Subject }).ToArrayAsync(Ct))
            .Select(x => (x.CanonicalName, x.Subject)).Order()];
    }

    private static async Task<(string Name, string Range, D.VulnerabilityDetection Detection, D.VulnerabilityUncertainReason? Reason, D.VulnerabilityResolution? Resolution)[]>
        FindingsAsync(VulnerabilityHarness h) => [.. (await h.FindingsAsync())
            .Select(x => (x.CanonicalName, x.Subject, x.Detection, x.UncertainReason, x.Resolution)).Order()];

    // A range contained in a group is a finding, affected when unconditional and uncertain with a condition; a partly affected
    // range is an overlap row and a disjoint one is clean. Advisory passes move ranges between the two as the group changes, a
    // rebuild replaces the overlap rows, and a withdrawn group removes its rows and resolves its findings.
    [Fact]
    public async Task Ranges_follow_their_groups_through_passes_rebuilds_and_withdrawals()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("mixed", Ranges("2026-02-01T00:00:00Z", whole: "5.0.0", part: "3.5.0"), Python("2026-02-01T00:00:00Z"));
        await h.ServeAsync(Evidence("^3.2.0"));
        await h.RunAsync();

        Assert.Equal([("pyw", ">=1.0,<2", D.VulnerabilityDetection.Uncertain, D.VulnerabilityUncertainReason.ConditionalRange, null),
            ("whole", "^4.1.0", D.VulnerabilityDetection.Affected, null, null)], await FindingsAsync(h));
        Assert.All(await h.FindingsAsync(), x => Assert.Equal((D.VulnerabilityOrigin.DeclaredRange, D.VulnerabilityMatchKind.DeclaredRange), (x.Origin, x.MatchKind)));
        Assert.Equal([("part", "^3.2.0")], await OverlapsAsync(h));
        await using (var db = h.TenantDb())
        {
            var coverage = await db.VulnerabilityCoverage.ToDictionaryAsync(x => (x.Ecosystem, x.Kind), x => x.Count, Ct);
            Assert.Equal((3L, 1L), (coverage[(E.Npm, D.VulnerabilityCoverageKind.EvaluatedSubjects)], coverage[(E.Pypi, D.VulnerabilityCoverageKind.EvaluatedSubjects)]));
            Assert.False(coverage.ContainsKey((E.Npm, D.VulnerabilityCoverageKind.DeclaredRangesNotEvaluated)));
        }

        // The pass reaches part through its key and whole through its finding: part is now contained, whole only partly affected.
        await h.AdvisoriesAsync("mixed", Ranges("2026-03-01T00:00:00Z", whole: "4.5.0", part: "4.0.0"));
        await h.FanOutAsync();
        await h.RunAsync();
        Assert.Equal([("part", "^3.2.0", D.VulnerabilityDetection.Affected, null, null),
            ("pyw", ">=1.0,<2", D.VulnerabilityDetection.Uncertain, D.VulnerabilityUncertainReason.ConditionalRange, null),
            ("whole", "^4.1.0", D.VulnerabilityDetection.Resolved, null, D.VulnerabilityResolution.AdvisoryChanged)], await FindingsAsync(h));
        Assert.Equal([("whole", "^4.1.0")], await OverlapsAsync(h));

        // A rebuild declares part with a second range above the fix and no longer declares pyw.
        await h.ServeAsync(Evidence("^3.2.0 || ^5.0.0", python: false));
        await h.RunAsync();
        Assert.Equal([("part", "^3.2.0", D.VulnerabilityDetection.Resolved, null, D.VulnerabilityResolution.Build),
            ("pyw", ">=1.0,<2", D.VulnerabilityDetection.Resolved, null, D.VulnerabilityResolution.Build),
            ("whole", "^4.1.0", D.VulnerabilityDetection.Resolved, null, D.VulnerabilityResolution.AdvisoryChanged)], await FindingsAsync(h));
        Assert.Equal([("part", "^3.2.0 || ^5.0.0"), ("whole", "^4.1.0")], await OverlapsAsync(h));

        // Only the overlap rows tie the repository to the withdrawn group.
        await h.AdvisoriesAsync("mixed", Ranges("2026-04-01T00:00:00Z", whole: "4.5.0", part: "4.0.0", withdrawn: "2026-04-01T00:00:00Z"));
        await h.FanOutAsync();
        await h.RunAsync();
        Assert.Empty(await OverlapsAsync(h));
        await using (var db = h.TenantDb())
            Assert.Null((await db.VulnerabilityCheckpoints.AsNoTracking().SingleAsync(Ct)).PassRevision);
    }

    // A withdrawn group resolves the findings of the ranges it contained.
    [Fact]
    public async Task A_withdrawn_group_resolves_its_range_findings()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("mixed", Python("2026-02-01T00:00:00Z"));
        await h.ServeAsync(Evidence("^3.2.0"));
        await h.RunAsync();
        Assert.Equal(D.VulnerabilityDetection.Uncertain, Assert.Single(await h.FindingsAsync()).Detection);
        await h.AdvisoriesAsync("mixed", Python("2026-03-01T00:00:00Z", withdrawn: "2026-03-01T00:00:00Z"));
        await h.FanOutAsync();
        await h.RunAsync();
        Assert.Equal((D.VulnerabilityDetection.Resolved, D.VulnerabilityResolution.AdvisoryWithdrawn),
            Assert.Single(await h.FindingsAsync()) is var finding ? (finding.Detection, finding.Resolution) : default);
    }

    // Two groups that partly affect a range each have an overlap row; a record linking them merges the groups, and the pass
    // replaces both rows with one of the surviving group.
    [Fact]
    public async Task A_merge_replaces_the_overlap_rows_of_the_absorbed_group()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("npm",
            OsvFixtures.Record("GHSA-aaaa-part-part", "2026-02-01T00:00:00Z", ["CVE-2026-1001"], affected: new JsonArray(Fixed("npm", "part", "3.5.0"))),
            OsvFixtures.Record("GHSA-bbbb-part-part", "2026-02-01T00:00:00Z", ["CVE-2026-1002"], affected: new JsonArray(Fixed("npm", "part", "3.4.0"))));
        await h.ServeAsync(Evidence("^3.2.0", python: false));
        await h.RunAsync();
        var groups = new[] { await h.GroupOfAsync("GHSA-aaaa-part-part"), await h.GroupOfAsync("GHSA-bbbb-part-part") };
        Assert.Equal(groups.Order(), await OverlapGroupsAsync(h));

        await h.AdvisoriesAsync("PyPI", OsvFixtures.Record("PYSEC-2026-9", "2026-03-01T00:00:00Z", ["CVE-2026-1001", "CVE-2026-1002"], ecosystem: "PyPI"));
        await h.FanOutAsync();
        await h.RunAsync();
        var survivor = await h.GroupOfAsync("GHSA-aaaa-part-part");
        Assert.Equal(survivor, await h.GroupOfAsync("GHSA-bbbb-part-part"));
        Assert.Contains(survivor, groups);
        Assert.Equal([survivor], await OverlapGroupsAsync(h));
        Assert.Empty(await h.FindingsAsync());
    }

    private static async Task<long[]> OverlapGroupsAsync(VulnerabilityHarness h)
    {
        await using var db = h.TenantDb();
        return await db.VulnerabilityRangeOverlaps.AsNoTracking().Select(x => x.GroupId).OrderBy(x => x).ToArrayAsync(Ct);
    }

    // Row reads join a range's findings and overlaps by its identity: the repository rows, the manifest's tree rows, the package
    // uses and package repositories; the coverage details count the partly affected ranges per ecosystem.
    [Fact]
    public async Task Reads_show_range_findings_and_partial_overlaps()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("mixed", Ranges("2026-02-01T00:00:00Z", whole: "5.0.0", part: "3.5.0"), Python("2026-02-01T00:00:00Z"));
        await h.ServeAsync(Evidence("^3.2.0"));
        await h.RunAsync();

        var rows = await ReadAsync(h, new ListRepositoryDependenciesRequest { RepositoryId = h.RepositoryId });
        Assert.Equal([("clear", AdvisoryCheck.Checked, 0L, 0L, 0L), ("part", AdvisoryCheck.Checked, 0L, 0L, 1L), ("pyw", AdvisoryCheck.Checked, 0L, 1L, 0L),
                ("whole", AdvisoryCheck.Checked, 1L, 0L, 0L)],
            rows.Rows.Select(x => (x.CanonicalName, x.Security!.Check, x.Security.OpenFindings, x.Security.UncertainFindings, x.Security.PartialOverlaps)).Order());

        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        var tree = await ReadAsync(h, new ListDependencyTreeRequest { RepositoryId = h.RepositoryId, Revision = projects.Revision!, Project = DependencyProjectKind.Manifest,
            Path = "web/package.json" });
        Assert.Equal([("clear", 0L, 0L), ("part", 0L, 1L), ("whole", 1L, 0L)],
            tree.Rows.Select(x => (x.Name, x.Security!.OpenFindings, x.Security.PartialOverlaps)).Order());

        var uses = await ReadAsync(h, new ListPackageUsesRequest { Ecosystem = CE.Npm, Name = "part" });
        Assert.Equal(("^3.2.0", 1L), Assert.Single(Assert.Single(uses.Repositories).Uses) is var use ? (use.Text, use.PartialOverlaps) : default);
        var repositories = await ReadAsync(h, new ListPackageRepositoriesRequest { Ecosystem = CE.Npm, Name = "part" });
        Assert.Equal(1L, Assert.Single(Assert.Single(repositories.Rows).Files).PartialOverlaps);
        Assert.Equal(0L, Assert.Single(Assert.Single((await ReadAsync(h, new ListPackageRepositoriesRequest { Ecosystem = CE.Npm, Name = "clear" })).Rows).Files).PartialOverlaps);

        var coverage = (await ReadAsync(h, new GetRepositorySecurityCoverageRequest { RepositoryId = h.RepositoryId })).Coverage;
        Assert.Equal(RepositorySecurityState.Scanned, coverage.State);
        Assert.Equal([(CE.Npm, 1L)], coverage.Details.Where(x => x.Kind == SecurityCoverageKind.PartlyAffectedRanges).Select(x => (x.Ecosystem, x.Count)));
        Assert.Equal(SecurityCoverageCategory.NotResolved, SecurityCoverageCategories.Of(SecurityCoverageKind.PartlyAffectedRanges));
    }
}
