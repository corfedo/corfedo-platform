using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Tests.Advisories;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Work;
using Corfedo.Intelligence.Vulnerabilities.Reads;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Intelligence.Tests.Vulnerabilities.VulnerabilityHarness;
using ContractEcosystem = Corfedo.Contracts.Dependencies.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Vulnerabilities.Reads;

[Trait("Category", "Integration")]
public sealed class SecurityOverviewReadTests
{
    private const string Critical = "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H";
    private const string High = "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:N/A:N";
    private const int ListLength = 10;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Package names that order the same ordinally and in the database's default collation, so the reference computation,
    // which ordered in the default collation, and the read model, which orders ordinally, rank them alike.
    private static readonly string[] Packages =
        ["alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel", "india", "juliet", "kilo", "lima", "mike", "november"];

    private const int RepositoryCount = 12;

    // Every section of the overview and the critical count equal the computation over findings they replace, for a caller with
    // security read on every repository (the tenant's workspace rows) and for callers restricted to subsets of every size (the
    // permitted repositories' rows), with ties in every ranking: more than ten needs-attention keys tied on rank and
    // repositories, upgrade candidates tied on rank and addressed findings, and repositories with equal open findings. The
    // upgrade walk gives the same top ten in batches of one, two or three versions as in its default batch, and after a matcher
    // change it returns nothing and counts every version as pending.
    [Fact]
    public async Task Sections_equal_the_findings_computation_on_both_paths_with_ties()
    {
        await using var h = await CreateAsync();
        var r = await SeedAsync(h);
        long[][] subsets = [[r[4]], [r[4], r[7]], [.. r[..3]], [.. r[3..9]], [.. r[1..]], r];

        await AssertSectionsAsync(h, null);
        foreach (var subset in subsets) await AssertSectionsAsync(h, subset);
        var reference = await ReferenceAsync(h, null);
        Assert.True(reference.NeedsAttention.Count == ListLength && reference.UpgradeCandidates.Count == ListLength
            && reference.MostAffectedRepositories.Count == ListLength, "the reference fills every list");
        Assert.True(await TiedBeyondListAsync(h), "keys tied with the tenth needs-attention row are cut off");
        Assert.Equal(reference.UpgradeCandidates[^1].AddressedFindings, reference.UpgradeCandidates[^2].AddressedFindings);
        Assert.Equal(reference.MostAffectedRepositories[^1].OpenFindings, reference.MostAffectedRepositories[^2].OpenFindings);

        foreach (var subset in new[] { null, subsets[3] })
        {
            var walked = await WalkAsync(h, subset, UpgradeCandidates.WalkBatch);
            Assert.NotEmpty(walked.Rows);
            foreach (var batch in new[] { 1, 2, 3 }) Assert.Equal(Json(walked), Json(await WalkAsync(h, subset, batch)));
        }

        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""UPDATE intelligence.upgrade_evaluations SET "MatcherVersion" = {VulnerabilityEcosystems.MatcherVersion + 1}""", Ct);
        var stale = await ReadAsync(h, new GetSecurityOverviewRequest());
        Assert.Empty(stale.UpgradeCandidates);
        Assert.True(stale.UpgradeCandidatesPending > reference.UpgradeCandidatesPending, "every evaluated version is pending");
        await AssertSectionsAsync(h, null);
        await AssertSectionsAsync(h, subsets[3]);
    }

    // Until the tenant's read model has this release's version, without a workspace row or with an older or newer version, the
    // overview reports that it is being prepared with live coverage and freshness and empty sections, and the critical count is
    // 0. The rebuild of an older version makes it current.
    [Fact]
    public async Task The_overview_and_the_critical_count_are_being_prepared_until_the_version_is_current()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-crit-crit-crit", "lodash", "4.17.21", severity: OsvFixtures.Cvss(Critical)));
        await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "4.17.19")), Npm("package-lock.json", ("chalk", "5.0.0")));
        await h.RunAsync();
        var expected = await ReferenceAsync(h, null);
        Assert.Equal(1L, expected.CriticalFindings);

        foreach (var version in new int?[] { null, SecurityOverviewReadModel.Version + 1, SecurityOverviewReadModel.Version - 1 })
        {
            if (version is { } v)
                await using (var db = h.SystemDb())
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO intelligence.security_workspaces ("TenantId", "Version") VALUES ({h.Tenant}, {v})
                        ON CONFLICT ("TenantId") DO UPDATE SET "Version" = excluded."Version"
                        """, Ct);
            foreach (var (authority, coverage) in new[] { (h.Serving.Forge.Identity.Authority, expected.Coverage),
                         (Only(h, h.RepositoryId), (await ReferenceAsync(h, [h.RepositoryId])).Coverage) })
            {
                var overview = await InvokeAsync(h, new GetSecurityOverviewRequest(), authority);
                Assert.True(overview.Preparing);
                Assert.Equal((0L, 0L, 0L, 0L, 0L, 0L, 0L), (overview.OpenFindings, overview.UncertainFindings, overview.AffectedRepositories,
                    overview.CriticalFindings, overview.CleanRepositories, overview.MalwarePackages, overview.UpgradeCandidatesPending));
                Assert.True(overview.NeedsAttention.Count + overview.MostAffectedRepositories.Count + overview.RecentAdvisories.Count
                    + overview.Severities.Count + overview.UpgradeCandidates.Count == 0, "the sections are empty");
                Assert.Equal((0L, 0L, 0L), (overview.Directness.Direct, overview.Directness.Transitive, overview.Directness.Unknown));
                Assert.NotEmpty(overview.Coverage);
                Assert.Equal(Json(coverage), Json(overview.Coverage));
                Assert.Equal(new CountCriticalFindingsResponse { OpenFindings = 0, Preparing = true },
                    await InvokeAsync(h, new CountCriticalFindingsRequest(), authority));
            }
        }

        Assert.Equal(JobResultKind.Completed, (await h.RebuildSecurityOverviewAsync()).Kind);
        Assert.Equal(new CountCriticalFindingsResponse { OpenFindings = 1, Preparing = false }, await InvokeAsync(h, new CountCriticalFindingsRequest()));
        await AssertSectionsAsync(h, null);
    }

    // A repository marked gone leaves the restricted reads at once, since the permitted array excludes it, and the all-access
    // reads at the next run for it, which the reconciliation requests.
    [Fact]
    public async Task A_gone_repository_leaves_the_restricted_path_at_once_and_the_all_access_path_with_its_run()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-crit-crit-crit", "lodash", "4.17.21", severity: OsvFixtures.Cvss(Critical)));
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "4.17.19")), Npm("package-lock.json", ("lodash", "4.17.19")));
        await h.RunAsync();
        await h.SecurityOverviewAsync();
        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""UPDATE catalog.repositories SET "GoneSince" = now() WHERE "RepositoryId" = {r[1]}""", Ct);

        var all = await InvokeAsync(h, new GetSecurityOverviewRequest());
        Assert.Equal((2L, 2L), (all.OpenFindings, all.AffectedRepositories));
        Assert.Equal(2L, (await InvokeAsync(h, new CountCriticalFindingsRequest())).OpenFindings);
        var restricted = await InvokeAsync(h, new GetSecurityOverviewRequest(), Only(h, r));
        Assert.Equal((1L, 1L, 1L), (restricted.OpenFindings, restricted.AffectedRepositories, restricted.CriticalFindings));
        Assert.Equal(1L, (await InvokeAsync(h, new CountCriticalFindingsRequest(), Only(h, r))).OpenFindings);

        await h.UpdateSecurityOverviewAsync(r[1]);
        Assert.Equal((1L, 1L), ((all = await InvokeAsync(h, new GetSecurityOverviewRequest())).OpenFindings, all.AffectedRepositories));
        await AssertSectionsAsync(h, null);
        await AssertSectionsAsync(h, r);
    }

    // The fixed versions of a needs-attention row come from the open findings of the repositories whose rows hold its key, so
    // on both paths a finding opened since its repository's last run joins them with that run, as it joins the row's counts.
    // The second repository's finding is uncertain at its run and opened after it; the first repository's finding is
    // dismissed after its run, so only the opened finding can give the row a fixed version.
    [Fact]
    public async Task A_finding_opened_after_its_repositorys_last_run_joins_the_fixed_versions_with_the_run()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-crit-crit-crit", "lodash", "4.17.21", severity: OsvFixtures.Cvss(Critical)));
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "4.17.19")), Npm("package-lock.json", ("lodash", "4.17.19")));
        await h.RunAsync();
        var findings = await h.FindingsAsync();
        var opened = findings.Single(x => x.RepositoryId == r[1]).FindingId;
        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.vulnerability_findings SET "Detection" = {(short)VulnerabilityDetection.Uncertain},
                    "UncertainReason" = {(short)VulnerabilityUncertainReason.InstalledVersionInvalid} WHERE "FindingId" = {opened}
                """, Ct);
        await h.SecurityOverviewAsync();
        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.vulnerability_findings SET "Detection" = {(short)VulnerabilityDetection.Affected}, "UncertainReason" = NULL
                WHERE "FindingId" = {opened}
                """, Ct);
        await h.DismissAsync(findings.Single(x => x.RepositoryId == r[0]));
        InvocationAuthority[] authorities = [h.Serving.Forge.Identity.Authority, Only(h, r)];

        foreach (var authority in authorities)
        {
            var row = Assert.Single((await InvokeAsync(h, new GetSecurityOverviewRequest(), authority)).NeedsAttention);
            Assert.Equal((1L, 1L), (row.Repositories, row.Findings));
            Assert.Empty(row.FixedVersions);
        }

        Assert.Equal(JobResultKind.Completed, (await h.UpdateSecurityOverviewAsync(r[1])).Kind);
        foreach (var authority in authorities)
        {
            var row = Assert.Single((await InvokeAsync(h, new GetSecurityOverviewRequest(), authority)).NeedsAttention);
            Assert.Equal((2L, 2L), (row.Repositories, row.Findings));
            Assert.Equal(["4.17.21"], row.FixedVersions);
        }
        await AssertSectionsAsync(h, null);
        await AssertSectionsAsync(h, r);
    }

    // The malware count reads classification and withdrawal from the advisory groups, so on both paths a group reclassified as
    // malware counts at once and a withdrawn one stops counting at once, before the analysis resolves its findings and before
    // any run of the read model.
    [Fact]
    public async Task A_reclassification_and_a_withdrawal_change_the_malware_count_at_once_on_both_paths()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("MAL-2026-0001", "evil", "9.9.9"), Advisory("MAL-2026-0002", "worse", "9.9.9"),
            Advisory("GHSA-sly1-sly1-sly1", "sly", "9.9.9"));
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("evil", "1.0.0"), ("sly", "1.0.0")), Npm("package-lock.json", ("worse", "1.0.0")));
        await h.RunAsync();
        await h.SecurityOverviewAsync();
        async Task<(long All, long Restricted)> MalwareAsync() =>
            ((await InvokeAsync(h, new GetSecurityOverviewRequest())).MalwarePackages,
                (await InvokeAsync(h, new GetSecurityOverviewRequest(), Only(h, r[0]))).MalwarePackages);
        Assert.Equal((2L, 1L), await MalwareAsync());

        // A record is malware by malicious-packages-origins.
        var malicious = Advisory("GHSA-sly1-sly1-sly1", "sly", "9.9.9", modified: "2026-03-01T00:00:00Z");
        malicious["database_specific"] = new JsonObject { ["malicious-packages-origins"] = new JsonArray() };
        await h.AdvisoriesAsync("npm", malicious);
        Assert.Equal((3L, 2L), await MalwareAsync());

        await h.AdvisoriesAsync("npm", Advisory("MAL-2026-0001", "evil", "9.9.9", modified: "2026-03-01T00:00:00Z", withdrawn: "2026-03-01T00:00:00Z"));
        Assert.Equal((2L, 1L), await MalwareAsync());

        await h.FanOutAsync();
        await h.RunAsync();
        await AssertSectionsAsync(h, null);
        await AssertSectionsAsync(h, [r[0]]);
    }

    // Names and versions compare ordinally on both paths: a package version spelled Jinja2 and jinja2 is shown as Jinja2 in
    // needs attention and upgrade candidates, and two versions of one advisory tied on rank and repositories order 1.0.0-RC1
    // before 1.0.0-rc1, where a locale collation such as en_US orders both the other way.
    [Fact]
    public async Task Display_names_and_tied_versions_order_ordinally()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("mixed", PypiAdvisory("PYSEC-2026-11", "jinja2", "3.1.5", OsvFixtures.Cvss(High)),
            Advisory("GHSA-crit-crit-crit", "lodash", "2.0.0", severity: OsvFixtures.Cvss(Critical)));
        var r = await h.ServeRepositoriesAsync(Poetry(("jinja2", "3.1.4", true)), Poetry(("Jinja2", "3.1.4", true)),
            Npm("package-lock.json", ("lodash", "1.0.0-rc1")), Npm("package-lock.json", ("lodash", "1.0.0-RC1")));
        await h.RunAsync();
        await h.TakeUpgradeRequestsAsync();
        await h.EvaluateUpgradesAsync();
        foreach (var authority in new[] { h.Serving.Forge.Identity.Authority, Only(h, r) })
        {
            var overview = await ReadAsync(h, new GetSecurityOverviewRequest(), authority);
            Assert.Equal([("lodash", "1.0.0-RC1"), ("lodash", "1.0.0-rc1"), ("Jinja2", "3.1.4")], overview.NeedsAttention.Select(x => (x.PackageName, x.Subject)));
            Assert.Equal([("lodash", "1.0.0-RC1"), ("lodash", "1.0.0-rc1"), ("Jinja2", "3.1.4")], overview.UpgradeCandidates.Select(x => (x.PackageName, x.Version)));
        }
    }

    // Twelve repositories with fourteen npm packages: each package in two or three repositories, at 1.0.0 in the first six and
    // 1.5.0 in the others, the first eight with a critical advisory fixed in 2.0.0 and the rest with a high one, alpha and bravo
    // with a second, high advisory fixed in 3.0.0, and november also with a malware advisory. Then a finding of each kind: dismissed,
    // uncertain, transitive, of unknown directness, of unknown severity, declared, and of a declared range. Advisories are
    // published on five dates, so recent advisories tie on the date. Upgrades are evaluated.
    private static async Task<long[]> SeedAsync(VulnerabilityHarness h)
    {
        List<JsonObject> advisories = [];
        for (var i = 0; i < Packages.Length; i++)
        {
            var code = Packages[i][..4];
            var record = Advisory($"GHSA-{code}-{code}-{code}", Packages[i], "2.0.0", severity: OsvFixtures.Cvss(i < 8 ? Critical : High));
            record["published"] = $"2026-01-0{i % 5 + 1}T00:00:00Z";
            advisories.Add(record);
        }
        advisories.Add(Advisory("GHSA-alp2-alp2-alp2", "alpha", "3.0.0", severity: OsvFixtures.Cvss(High)));
        advisories.Add(Advisory("GHSA-bra2-bra2-bra2", "bravo", "3.0.0", severity: OsvFixtures.Cvss(High)));
        advisories.Add(Advisory("MAL-2026-0001", "november", "9.9.9"));
        await h.AdvisoriesAsync("npm", [.. advisories]);

        var outputs = Enumerable.Range(0, RepositoryCount).Select(repository => Npm("package-lock.json", [.. Packages
            .Where((_, i) => repository == i % RepositoryCount || repository == (i + 3) % RepositoryCount || i < 4 && repository == (i + 6) % RepositoryCount)
            .Select(name => (name, repository < 6 ? "1.0.0" : "1.5.0"))])).ToArray();
        var r = await h.ServeRepositoriesAsync(outputs);
        await h.RunAsync();

        var findings = await h.FindingsAsync();
        VulnerabilityFinding Of(int repository, string package) => findings.First(x => x.RepositoryId == r[repository] && x.CanonicalName == package);
        await h.DismissAsync(Of(10, "hotel"));
        await using (var db = h.SystemDb())
        {
            const short uncertain = (short)VulnerabilityDetection.Uncertain, invalid = (short)VulnerabilityUncertainReason.InstalledVersionInvalid;
            const short unknown = (short)AdvisorySeverity.NotCalculated, declared = (short)VulnerabilityOrigin.Declared, range = (short)VulnerabilityOrigin.DeclaredRange;
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.vulnerability_findings SET "Detection" = {uncertain}, "UncertainReason" = {invalid} WHERE "FindingId" = {Of(9, "golf").FindingId}
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""UPDATE intelligence.vulnerability_findings SET "IsDirect" = false WHERE "FindingId" = {Of(0, "alpha").FindingId}""", Ct);
            await db.Database.ExecuteSqlAsync($"""UPDATE intelligence.vulnerability_findings SET "IsDirect" = NULL WHERE "FindingId" = {Of(3, "alpha").FindingId}""", Ct);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.vulnerability_findings SET "IsDirect" = false, "Severity" = {unknown} WHERE "FindingId" = {Of(2, "charlie").FindingId}
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.vulnerability_findings SET "Origin" = {declared} WHERE "FindingId" IN ({Of(0, "mike").FindingId}, {Of(3, "mike").FindingId})
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.vulnerability_findings SET "Origin" = {range}, "Subject" = '^1.0.0' WHERE "FindingId" = {Of(1, "kilo").FindingId}
                """, Ct);
        }
        await h.TakeUpgradeRequestsAsync();
        await h.EvaluateUpgradesAsync();
        return r;
    }

    // Whether a needs-attention key outside the reference's ten ties with the tenth on rank and repositories.
    private static async Task<bool> TiedBeyondListAsync(VulnerabilityHarness h)
    {
        await using var db = h.TenantDb();
        var ranked = await SecurityReadModel.Open(db.VulnerabilityFindings.AsNoTracking())
            .GroupBy(x => new { x.GroupId, x.Ecosystem, x.CanonicalName, x.Subject })
            .Select(g => new { Rank = g.Max(x => x.SeverityRank), Repositories = g.Select(x => x.RepositoryId).Distinct().Count() })
            .OrderByDescending(x => x.Rank).ThenByDescending(x => x.Repositories).ToArrayAsync(Ct);
        return ranked.Length > ListLength && ranked[ListLength].Equals(ranked[ListLength - 1]);
    }

    // The overview and the critical count of a caller, with every repository or only the given ones, equal the reference.
    // Freshness is read live by both and not compared.
    private static async Task AssertSectionsAsync(VulnerabilityHarness h, long[]? only)
    {
        var authority = only is null ? h.Serving.Forge.Identity.Authority : Only(h, only);
        var expected = await ReferenceAsync(h, only);
        var actual = await ReadAsync(h, new GetSecurityOverviewRequest(), authority);
        Assert.False(actual.Preparing);
        Assert.Equal(Json(expected), Json(actual with { Freshness = expected.Freshness }));
        Assert.Equal(new CountCriticalFindingsResponse { OpenFindings = expected.CriticalFindings, Preparing = false },
            await ReadAsync(h, new CountCriticalFindingsRequest(), authority));
    }

    private static async Task<(SecurityUpgradeCandidate[] Rows, long Pending)> WalkAsync(VulnerabilityHarness h, long[]? only, int batch)
    {
        await using var db = h.TenantDb();
        return await UpgradeCandidates.ListAsync(db, new SecurityOverviewScope { TenantId = h.Tenant, Repositories = only }, ListLength, Ct, batch);
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true });

    private static InvocationAuthority Only(VulnerabilityHarness h, params long[] repositories)
    {
        var authority = h.Serving.Forge.Identity.Authority;
        return authority with { Selection = authority.Selection with { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = repositories } } };
    }

    // The read model's jobs bring it up to date first.
    private static async Task<T> ReadAsync<T>(VulnerabilityHarness h, IOperation<T> request, InvocationAuthority? authority = null)
    {
        await h.SecurityOverviewAsync();
        return await InvokeAsync(h, request, authority);
    }

    private static async Task<T> InvokeAsync<T>(VulnerabilityHarness h, IOperation<T> request, InvocationAuthority? authority = null) =>
        await h.Serving.Forge.Gateway(false).InvokeAsync(request, authority ?? h.Serving.Forge.Identity.Authority, Ct);

    // The overview as computed from findings before the read model: every count and ranking grouped from the open and
    // uncertain findings of the active repositories not gone from their forge, all of them or only the given ones.
    private static async Task<GetSecurityOverviewResponse> ReferenceAsync(VulnerabilityHarness h, long[]? only)
    {
        await using var db = h.TenantDb();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, Ct);
        var visible = (await db.Repositories.AsNoTracking().Where(x => x.Lifecycle == RepositoryLifecycle.Active && x.GoneSince == null)
            .Select(x => new { x.RepositoryId, x.CurrentName }).ToArrayAsync(Ct))
            .Where(x => only is null || only.Contains(x.RepositoryId)).ToDictionary(x => x.RepositoryId, x => x.CurrentName);
        long[] ids = [.. visible.Keys];
        var findings = db.VulnerabilityFindings.AsNoTracking().Where(x => ids.Contains(x.RepositoryId));
        var open = SecurityReadModel.Open(findings);

        var counts = await open.GroupBy(x => new { x.RepositoryId, x.SeverityRank, x.IsDirect })
            .Select(g => new { g.Key.RepositoryId, g.Key.SeverityRank, g.Key.IsDirect, Findings = g.LongCount() }).ToArrayAsync(Ct);
        var perRepository = counts.GroupBy(x => x.RepositoryId).Select(g => new { RepositoryId = g.Key, Open = g.Sum(x => x.Findings) }).ToArray();
        var uncertain = await findings.Where(x => x.Detection == VulnerabilityDetection.Uncertain && x.DismissalReason == null).GroupBy(x => x.RepositoryId)
            .Select(g => new { RepositoryId = g.Key, Findings = g.LongCount() }).ToArrayAsync(Ct);
        var unresolved = perRepository.Select(x => x.RepositoryId).Concat(uncertain.Select(x => x.RepositoryId)).ToHashSet();
        var malware = await findings.Where(x => x.Detection != VulnerabilityDetection.Resolved && x.DismissalReason == null
                && db.AdvisoryGroups.Any(g => g.GroupId == x.GroupId && !g.Withdrawn && g.Classification == AdvisoryClassification.Malware))
            .Select(x => new { x.Ecosystem, x.CanonicalName }).Distinct().LongCountAsync(Ct);
        var states = await SecurityReadModel.StatesAsync(db, h.Tenant, ids, Ct);

        var attention = await open.GroupBy(x => new { x.GroupId, x.Ecosystem, x.CanonicalName, x.Subject })
            .Select(g => new
            {
                g.Key.GroupId, g.Key.Ecosystem, g.Key.CanonicalName, g.Key.Subject, PackageName = g.Min(x => x.PackageName), Rank = g.Max(x => x.SeverityRank),
                Repositories = g.Select(x => x.RepositoryId).Distinct().Count(), Findings = g.LongCount()
            })
            .OrderByDescending(x => x.Rank).ThenByDescending(x => x.Repositories).ThenBy(x => x.GroupId).ThenBy(x => x.CanonicalName).ThenBy(x => x.Subject)
            .Take(ListLength).ToArrayAsync(Ct);
        long[] attentionGroups = [.. attention.Select(x => x.GroupId).Distinct()];
        var attentionFindings = await open.Where(x => attentionGroups.Contains(x.GroupId))
            .Select(x => new { x.FindingId, x.GroupId, x.Ecosystem, x.CanonicalName, x.Subject }).ToArrayAsync(Ct);
        var fixes = await SecurityReadModel.FixedVersionsAsync(db, [.. attentionFindings.Select(x => x.FindingId)], Ct);

        var recent = await db.Database.SqlQuery<RecentRow>($"""
            SELECT f."GroupId", count(*) AS "Findings",
                (SELECT min(r."Published") FROM intelligence.advisory_group_members m JOIN intelligence.advisory_records r ON r."OsvId" = m."Token"
                    WHERE m."GroupId" = f."GroupId") AS "Published"
            FROM intelligence.vulnerability_findings f
            WHERE f."TenantId" = {h.Tenant} AND f."RepositoryId" = ANY({ids}) AND f."Detection" = {(short)VulnerabilityDetection.Affected}
                AND f."DismissalReason" IS NULL
            GROUP BY f."GroupId"
            ORDER BY "Published" DESC NULLS LAST, f."GroupId" DESC
            LIMIT {ListLength}
            """).ToArrayAsync(Ct);
        var (upgrades, pendingUpgrades) = await UpgradesAsync(db, open);
        var headings = await SecurityReadModel.HeadingsAsync(db, attentionGroups.Concat(recent.Select(x => x.GroupId)), Ct);

        return new()
        {
            OpenFindings = perRepository.Sum(x => x.Open), UncertainFindings = uncertain.Sum(x => x.Findings), AffectedRepositories = perRepository.Length,
            CriticalFindings = counts.Where(x => x.SeverityRank == 5).Sum(x => x.Findings),
            Severities = Severities(counts.Select(x => (x.SeverityRank, x.Findings))),
            Directness = new()
            {
                Direct = counts.Where(x => x.IsDirect == true).Sum(x => x.Findings), Transitive = counts.Where(x => x.IsDirect == false).Sum(x => x.Findings),
                Unknown = counts.Where(x => x.IsDirect == null).Sum(x => x.Findings)
            },
            MalwarePackages = malware, UpgradeCandidates = upgrades, UpgradeCandidatesPending = pendingUpgrades,
            Coverage = SecurityReadModel.Coverage(states),
            CleanRepositories = states.LongCount(x => x.Value == RepositorySecurityState.Scanned && !unresolved.Contains(x.Key)),
            Freshness = await SecurityReadModel.RepositoryFreshnessAsync(db, ids, Ct),
            NeedsAttention = [.. attention.Select(x => new SecurityAttentionGroup
            {
                Advisory = headings[x.GroupId], Ecosystem = (ContractEcosystem)x.Ecosystem, PackageName = x.PackageName ?? x.CanonicalName, Subject = x.Subject,
                Severity = SecurityReadModel.FromRank(x.Rank), Repositories = x.Repositories, Findings = x.Findings,
                FixedVersions = [.. attentionFindings.Where(f => f.GroupId == x.GroupId && f.Ecosystem == x.Ecosystem && f.CanonicalName == x.CanonicalName && f.Subject == x.Subject)
                    .SelectMany(f => fixes.GetValueOrDefault(f.FindingId) ?? []).Distinct().Order(StringComparer.Ordinal)]
            })],
            MostAffectedRepositories = [.. perRepository.OrderByDescending(x => x.Open).ThenBy(x => visible[x.RepositoryId], StringComparer.Ordinal).Take(ListLength)
                .Select(x => new SecurityRepositoryCount { RepositoryId = x.RepositoryId, Name = visible[x.RepositoryId], OpenFindings = x.Open,
                    Severities = Severities(counts.Where(c => c.RepositoryId == x.RepositoryId).Select(c => (c.SeverityRank, c.Findings))) })],
            RecentAdvisories = [.. recent.Select(x => new SecurityRecentAdvisory { Advisory = headings[x.GroupId], Published = x.Published, OpenFindings = x.Findings })],
            Preparing = false
        };
    }

    private sealed record RecentRow
    {
        public long GroupId { get; init; }
        public long Findings { get; init; }
        public DateTimeOffset? Published { get; init; }
    }

    private static SecuritySeverityCount[] Severities(IEnumerable<(short Rank, long Findings)> counts) =>
        [.. counts.GroupBy(x => x.Rank).Where(g => g.Sum(x => x.Findings) > 0).OrderByDescending(g => g.Key)
            .Select(g => new SecuritySeverityCount { Severity = SecurityReadModel.FromRank(g.Key), Findings = g.Sum(x => x.Findings) })];

    private sealed record EvaluationRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Version { get; init; } = "";
        public long[] ActiveGroups { get; init; } = [];
    }

    private sealed record CandidateRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Version { get; init; } = "";
        public int Ordinal { get; init; }
        public string Candidate { get; init; } = "";
        public long[] SourceGroups { get; init; } = [];
        public long[] AffectingGroups { get; init; } = [];
        public long[] UncertainGroups { get; init; } = [];
    }

    // Upgrade candidates as chosen per package version over every concrete open finding: among the version's candidates a held
    // group publishes, the one addressing most findings, the lowest ordinal on a tie; the ten most severe, then by findings
    // addressed, package name and version. Versions without an evaluation by the current matcher are pending.
    private static async Task<(SecurityUpgradeCandidate[] Rows, long Pending)> UpgradesAsync(CorfedoDbContext db, IQueryable<VulnerabilityFinding> open)
    {
        var rows = await UpgradeCandidates.Concrete(open)
            .GroupBy(x => new { x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId })
            .Select(g => new
            {
                g.Key.Ecosystem, g.Key.CanonicalName, g.Key.Subject, g.Key.GroupId, PackageName = g.Min(x => x.PackageName), Rank = g.Max(x => x.SeverityRank),
                Findings = g.LongCount(), Origin = g.Min(x => x.Origin)
            })
            .ToArrayAsync(Ct);
        var versions = rows.Where(x => VulnerabilityEcosystems.Of(x.Ecosystem) is not null).GroupBy(x => (x.Ecosystem, x.CanonicalName, x.Subject)).ToArray();
        int[] ecosystems = [.. versions.Select(x => (int)x.Key.Ecosystem)];
        string[] names = [.. versions.Select(x => x.Key.CanonicalName)];
        string[] subjects = [.. versions.Select(x => x.Key.Subject)];
        var evaluations = (await db.Database.SqlQuery<EvaluationRow>($"""
                SELECT e."Ecosystem", e."CanonicalName", e."Version", e."ActiveGroups"
                FROM unnest({ecosystems}, {names}, {subjects}) AS k("Ecosystem", "CanonicalName", "Version")
                JOIN intelligence.upgrade_evaluations e ON e."Ecosystem" = k."Ecosystem" AND e."CanonicalName" = k."CanonicalName" AND e."Version" = k."Version"
                WHERE e."MatcherVersion" = {VulnerabilityEcosystems.MatcherVersion}
                """).ToArrayAsync(Ct))
            .ToDictionary(x => ((DependencyEcosystem)x.Ecosystem, x.CanonicalName, x.Version));
        var candidates = (await db.Database.SqlQuery<CandidateRow>($"""
                SELECT c."Ecosystem", c."CanonicalName", c."Version", c."Ordinal", c."Candidate", c."SourceGroups", c."AffectingGroups", c."UncertainGroups"
                FROM unnest({ecosystems}, {names}, {subjects}) AS k("Ecosystem", "CanonicalName", "Version")
                JOIN intelligence.upgrade_candidates c ON c."Ecosystem" = k."Ecosystem" AND c."CanonicalName" = k."CanonicalName" AND c."Version" = k."Version"
                """).ToArrayAsync(Ct))
            .ToLookup(x => ((DependencyEcosystem)x.Ecosystem, x.CanonicalName, x.Version));

        List<(SecurityUpgradeCandidate Row, short Rank)> results = [];
        foreach (var version in versions)
        {
            if (!evaluations.TryGetValue(version.Key, out var evaluation)) continue;
            var active = evaluation.ActiveGroups.ToHashSet();
            var held = version.Select(x => x.GroupId).ToHashSet();
            bool Addresses(CandidateRow candidate, long group) =>
                active.Contains(group) && !candidate.AffectingGroups.Contains(group) && !candidate.UncertainGroups.Contains(group);
            (string Version, long Addressed, short Rank, long Remaining)? best = null;
            foreach (var candidate in candidates[version.Key].Where(x => x.SourceGroups.Any(held.Contains)).OrderBy(x => x.Ordinal))
            {
                var addressed = version.Where(x => Addresses(candidate, x.GroupId)).ToArray();
                var count = addressed.Sum(x => x.Findings);
                if (count > (best?.Addressed ?? 0))
                    best = (candidate.Candidate, count, addressed.Max(x => x.Rank), candidate.AffectingGroups.Length + candidate.UncertainGroups.Length);
            }
            if (best is not { } chosen) continue;
            results.Add((new SecurityUpgradeCandidate
            {
                Ecosystem = (ContractEcosystem)version.Key.Ecosystem, CanonicalName = version.Key.CanonicalName,
                PackageName = version.Select(x => x.PackageName).Min(StringComparer.Ordinal) ?? version.Key.CanonicalName, Version = version.Key.Subject,
                Declared = version.Min(x => x.Origin) == VulnerabilityOrigin.Declared, Candidate = chosen.Version, Severity = SecurityReadModel.FromRank(chosen.Rank),
                AddressedFindings = chosen.Addressed, OpenFindings = version.Sum(x => x.Findings), RemainingAdvisories = chosen.Remaining
            }, chosen.Rank));
        }
        var ranked = results.OrderByDescending(x => x.Rank).ThenByDescending(x => x.Row.AddressedFindings)
            .ThenBy(x => x.Row.PackageName, StringComparer.Ordinal).ThenBy(x => x.Row.Version, StringComparer.Ordinal).Take(ListLength).Select(x => x.Row).ToArray();
        return (ranked, versions.LongCount(x => !evaluations.ContainsKey(x.Key)));
    }
}
