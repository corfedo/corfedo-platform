using System.Globalization;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Tests.Advisories;
using Corfedo.Intelligence.Tests.Dependencies;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Work;
using Corfedo.Intelligence.Dependencies.Packages;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Intelligence.Tests.Vulnerabilities.VulnerabilityHarness;

namespace Corfedo.Intelligence.Tests.Vulnerabilities;

[Trait("Category", "Integration")]
public sealed class SecurityOverviewReadModelTests
{
    private const string Critical = "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H";
    private const string High = "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:N/A:N";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // After analysis each repository's rows group its open and uncertain, undismissed findings and the workspace rows are
    // their sums; a second run changes nothing. A dismissal requests an immediate run that subtracts the finding, a reopening
    // adds it back, and the rebuild yields the same rows.
    [Fact]
    public async Task Runs_keep_repository_rows_equal_to_findings_and_workspace_rows_their_sums_through_triage()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-crit-crit-crit", "lodash", "4.17.21", severity: OsvFixtures.Cvss(Critical)),
            Advisory("GHSA-high-high-high", "lodash", "4.17.22", severity: OsvFixtures.Cvss(High)),
            Advisory("GHSA-none-none-none", "minimist", "1.2.6"));
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "4.17.19"), ("minimist", "1.2.5")),
            Npm("package-lock.json", ("lodash", "4.17.19")), Npm("package-lock.json", ("chalk", "5.0.0")));
        await h.RunAsync();
        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.vulnerability_findings SET "Detection" = {(short)VulnerabilityDetection.Uncertain},
                    "UncertainReason" = {(short)VulnerabilityUncertainReason.InstalledVersionInvalid}, "IsDirect" = NULL
                WHERE "RepositoryId" = {r[1]} AND "GroupId" = (SELECT "GroupId" FROM intelligence.advisory_group_members WHERE "Token" = 'GHSA-high-high-high')
                """, Ct);
        await h.SecurityOverviewAsync();
        await AssertModelAsync(h);
        Assert.Contains($"workspace {(int)DependencyEcosystem.Npm} lodash 4.17.19 {await h.GroupOfAsync("GHSA-crit-crit-crit")} 2 2 0 [0,0,0,0,0,2] [0,0,0,0,0,2] 2 2 5",
            await StateAsync(h));
        var state = await StateAsync(h);
        await using (var db = DependencyProjectionTests.Db(h.Serving))
        await using (var job = await DependencyProjectionTests.RunningJobAsync(h.Serving))
            Assert.False(await SecurityOverviewReadModel.UpdateAsync(db, job.Run, h.Tenant, r[0], Ct));
        Assert.Equal(state, await StateAsync(h));

        var criticalGroup = await h.GroupOfAsync("GHSA-crit-crit-crit");
        var critical = (await h.FindingsAsync()).Single(x => x.RepositoryId == r[0] && x.GroupId == criticalGroup);
        await ClearRequestsAsync(h);
        await h.DismissAsync(critical);
        var request = Assert.Single(await h.Serving.Forge.Jobs.OutstandingAsync(SecurityOverviewReadModel.Definition, Ct));
        Assert.Equal(r[0].ToString(CultureInfo.InvariantCulture), request.SubjectId);
        // Due at once rather than after the analysis debounce of 30 seconds; the database clock may run slightly ahead.
        Assert.True(request.DueAt < DateTimeOffset.UtcNow.AddSeconds(10), $"due {request.DueAt:O}");
        Assert.Equal(JobResultKind.Completed, (await h.UpdateSecurityOverviewAsync(r[0])).Kind);
        await AssertModelAsync(h);
        Assert.Contains($"workspace {(int)DependencyEcosystem.Npm} lodash 4.17.19 {critical.GroupId} 1 1 0 [0,0,0,0,0,1] [0,0,0,0,0,1] 1 1 5", await StateAsync(h));

        await h.ReopenAsync((await h.FindingsAsync()).Single(x => x.FindingId == critical.FindingId));
        Assert.Equal(JobResultKind.Completed, (await h.UpdateSecurityOverviewAsync(r[0])).Kind);
        await AssertModelAsync(h);
        Assert.Equal(state, await StateAsync(h));
        Assert.Equal(state, await RebuiltAsync(h));
    }

    // A record linking two groups merges their findings, and a matcher change re-evaluates the repositories; the materializer
    // requests the runs, after which the rows equal the findings again.
    [Fact]
    public async Task Merged_groups_and_a_matcher_change_are_followed_by_the_requested_runs()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-aaaa-llll-llll", "lodash", "4.17.21", aliases: ["CVE-2026-1001"]),
            Advisory("GHSA-bbbb-llll-llll", "lodash", "4.17.21", aliases: ["CVE-2026-1002"], severity: OsvFixtures.Cvss(High)));
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "4.17.19")), Npm("package-lock.json", ("lodash", "4.17.20")));
        await h.RunAsync();
        await h.SecurityOverviewAsync();
        await AssertModelAsync(h);
        Assert.Equal(4, (await StateAsync(h)).Count(x => x.StartsWith("key ", StringComparison.Ordinal)));

        await ClearRequestsAsync(h);
        await h.AdvisoriesAsync("PyPI", OsvFixtures.Record("PYSEC-2026-1", "2026-03-01T00:00:00Z", ["CVE-2026-1001", "CVE-2026-1002"], ecosystem: "PyPI"));
        await h.FanOutAsync();
        await h.RunAsync();
        Assert.Equal([$"{r[0]}", $"{r[1]}"], (await h.RequestsAsync(SecurityOverviewReadModel.Definition)).Select(x => x.Key!).Order(StringComparer.Ordinal));
        foreach (var repository in r) await h.UpdateSecurityOverviewAsync(repository);
        await AssertModelAsync(h);
        Assert.Equal(2, (await StateAsync(h)).Count(x => x.StartsWith("key ", StringComparison.Ordinal)));

        await using (var db = h.TenantDb())
            await db.Database.ExecuteSqlAsync($"""UPDATE intelligence.vulnerability_projections SET "MatcherVersion" = {VulnerabilityEcosystems.MatcherVersion + 1}""", Ct);
        await h.ReconcileAsync();
        await h.RunAsync();
        await h.SecurityOverviewAsync();
        await AssertModelAsync(h);
        Assert.Equal(await StateAsync(h), await RebuiltAsync(h));
    }

    // A repository marked gone leaves the model through the reconciliation's request and comes back the same way; a stamp
    // older than the newest change of its findings is requested; cleanup of a deleted repository subtracts and deletes its
    // rows inline, and the reconciliation then has nothing to request.
    [Fact]
    public async Task Gone_returning_changed_and_deleted_repositories_are_reconciled()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-isol-isol-isol", "lodash", "4.17.21"), Advisory("GHSA-mini-mini-mini", "minimist", "1.2.6"));
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "4.17.19"), ("minimist", "1.2.5")), Npm("package-lock.json", ("lodash", "4.17.19")));
        await h.RunAsync();
        await h.SecurityOverviewAsync();
        await AssertModelAsync(h);
        Assert.Empty(await ReconcileAsync(h));

        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""UPDATE catalog.repositories SET "GoneSince" = now() WHERE "RepositoryId" = {r[1]}""", Ct);
        Assert.Equal([$"{r[1]}"], await ReconcileAsync(h));
        await h.UpdateSecurityOverviewAsync(r[1]);
        await AssertModelAsync(h);
        Assert.DoesNotContain(await StateAsync(h), x => x.StartsWith($"key {r[1]} ", StringComparison.Ordinal));
        Assert.Empty(await ReconcileAsync(h));

        await using (var db = h.SystemDb())
        {
            await db.Database.ExecuteSqlAsync($"""UPDATE catalog.repositories SET "GoneSince" = NULL WHERE "RepositoryId" = {r[1]}""", Ct);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.vulnerability_findings SET "ChangedAt" = now() + interval '1 minute', "Severity" = {(short)AdvisorySeverity.Critical}
                WHERE "RepositoryId" = {r[0]} AND "CanonicalName" = 'minimist'
                """, Ct);
        }
        Assert.Equal([$"{r[0]}", $"{r[1]}"], await ReconcileAsync(h));
        foreach (var repository in r) await h.UpdateSecurityOverviewAsync(repository);
        await AssertModelAsync(h);
        Assert.Empty(await ReconcileAsync(h));

        await using (var db = h.TenantDb())
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var repository = await db.Repositories.SingleAsync(x => x.RepositoryId == r[0], Ct);
            repository.Lifecycle = RepositoryLifecycle.Deleting; repository.Revision++;
            db.RepositoryCleanupIntents.Add(new() { TenantId = h.Tenant, RepositoryId = r[0], FenceRevision = repository.Revision, RequestedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
        }
        await using (var db = DependencyProjectionTests.Db(h.Serving)) await DependencyCleanup.RemoveRepositoryAsync(db, h.Tenant, r[0], Ct);
        await AssertModelAsync(h);
        Assert.DoesNotContain(await StateAsync(h), x => x.Contains("minimist", StringComparison.Ordinal));
        Assert.Empty(await ReconcileAsync(h));
        Assert.Equal(await StateAsync(h), await RebuiltAsync(h));
    }

    // Runs of a tenant without a workspace row, or with a version of another release, write nothing. The reconciliation
    // requests the rebuild of a tenant without a row or with an older version, never of one a newer release built, and the
    // rebuild sets this release's version with rows equal to the findings.
    [Fact]
    public async Task Runs_without_a_current_version_write_nothing_and_the_rebuild_sets_it()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-isol-isol-isol", "lodash", "4.17.21"));
        await h.ServeAsync(Npm("package-lock.json", ("lodash", "4.17.19")));
        await h.RunAsync();

        Assert.Equal(JobResultKind.Completed, (await h.UpdateSecurityOverviewAsync(h.RepositoryId)).Kind);
        Assert.Empty(await StateAsync(h));
        Assert.Contains(h.Tenant, await RebuildRequestsAsync(h));

        foreach (var version in new[] { SecurityOverviewReadModel.Version + 1, 0 })
        {
            await using (var db = h.SystemDb())
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO intelligence.security_workspaces ("TenantId", "Version") VALUES ({h.Tenant}, {version})
                    ON CONFLICT ("TenantId") DO UPDATE SET "Version" = excluded."Version"
                    """, Ct);
            Assert.Equal(JobResultKind.Completed, (await h.UpdateSecurityOverviewAsync(h.RepositoryId)).Kind);
            Assert.Empty(await StateAsync(h));
            Assert.Equal(version == 0, (await RebuildRequestsAsync(h)).Contains(h.Tenant));
        }

        Assert.Equal(JobResultKind.Completed, (await h.RebuildSecurityOverviewAsync()).Kind);
        await using (var db = h.TenantDb()) Assert.Equal(SecurityOverviewReadModel.Version, (await db.SecurityWorkspaces.SingleAsync(Ct)).Version);
        await AssertModelAsync(h);
        Assert.NotEmpty(await StateAsync(h));
        Assert.DoesNotContain(h.Tenant, await RebuildRequestsAsync(h));
    }

    // An evaluation that changes only a finding's spelling and directness writes it without a touch: its revision and change
    // time stay, the package directory is not requested, and the security overview is, after which its rows follow the
    // findings.
    [Fact]
    public async Task A_finding_written_without_a_touch_requests_the_run_that_follows_it()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("PyPI", PypiAdvisory("PYSEC-2026-11", "jinja2", "3.1.5", OsvFixtures.Cvss(High)));
        await h.ServeAsync(Poetry(("jinja2", "3.1.4", true)));
        await h.RunAsync();
        await h.SecurityOverviewAsync();
        await AssertModelAsync(h);
        var before = Assert.Single(await h.FindingsAsync());

        await h.ReplaceEvidenceAsync(h.RepositoryId, Poetry(("Jinja2", "3.1.4", false)));
        await h.DeleteRequestsAsync();
        await h.ReconcileAsync();
        await ClearRequestsAsync(h);
        await h.Serving.Forge.Jobs.ClearAsync(PackageDirectoryRollup.Definition, Ct);
        await h.RunAsync();
        var after = Assert.Single(await h.FindingsAsync());
        Assert.Equal((before.FindingId, before.Revision, before.ChangedAt, "Jinja2", (bool?)false),
            (after.FindingId, after.Revision, after.ChangedAt, after.PackageName, after.IsDirect));
        Assert.Empty(await h.RequestsAsync(PackageDirectoryRollup.Definition));
        Assert.Equal([$"{h.RepositoryId}"], (await h.RequestsAsync(SecurityOverviewReadModel.Definition)).Select(x => x.Key!));

        Assert.Equal(JobResultKind.Completed, (await h.UpdateSecurityOverviewAsync(h.RepositoryId)).Kind);
        await AssertModelAsync(h);
        var state = await StateAsync(h);
        Assert.Contains(state, x => x.StartsWith($"key {h.RepositoryId} {(int)DependencyEcosystem.Pypi} jinja2 3.1.4 ", StringComparison.Ordinal) && x.Contains(" Jinja2 ", StringComparison.Ordinal));
        Assert.Contains($"count {h.RepositoryId} 4 {(int)DependencyDirectness.Transitive} 1 0", state);
    }

    // An update or a rebuild that cannot get the workspace row within 5 s requests itself again and completes, so it uses up no
    // attempt; once the row is free, the requested run brings the rows to the findings.
    [Fact]
    public async Task An_update_or_rebuild_waiting_for_the_workspace_row_is_requested_again_instead_of_failing()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-isol-isol-isol", "lodash", "4.17.21"));
        await h.ServeAsync(Npm("package-lock.json", ("lodash", "4.17.19")));
        await h.RunAsync();
        Assert.Equal(JobResultKind.Completed, (await h.RebuildSecurityOverviewAsync()).Kind);
        // The workspace row stays current with no rows under it.
        await using (var db = h.TenantDb())
        {
            await db.SecurityRepositories.ExecuteDeleteAsync(Ct);
            await db.SecurityWorkspaceKeys.ExecuteDeleteAsync(Ct);
            await db.SecurityWorkspaceVersions.ExecuteDeleteAsync(Ct);
        }
        await ClearRequestsAsync(h);

        await using (var holder = h.TenantDb())
        await using (var transaction = await holder.Database.BeginTransactionAsync(Ct))
        {
            await holder.Database.ExecuteSqlAsync($"""SELECT 1 FROM intelligence.security_workspaces WHERE "TenantId" = {h.Tenant} FOR UPDATE""", Ct);
            Assert.Equal(JobResultKind.Completed, (await h.UpdateSecurityOverviewAsync(h.RepositoryId)).Kind);
            Assert.Equal(JobResultKind.Completed, (await h.RebuildSecurityOverviewAsync()).Kind);
        }
        Assert.Equal([(h.Tenant, $"{h.RepositoryId}")], await h.RequestsAsync(SecurityOverviewReadModel.Definition));
        Assert.Equal([(h.Tenant, $"{h.Tenant:D}")], await h.RequestsAsync(SecurityOverviewReadModel.RebuildDefinition));
        Assert.Empty(await StateAsync(h));

        Assert.Equal(JobResultKind.Completed, (await h.UpdateSecurityOverviewAsync(h.RepositoryId)).Kind);
        await AssertModelAsync(h);
        Assert.NotEmpty(await StateAsync(h));
    }

    // Cleanup of a deleted repository under a newer release's version leaves every row. That release's reconciliation finds
    // the stamp of a repository that no longer counts and its run subtracts the rows; a stamp whose repository row is gone is
    // requested and removed the same way.
    [Fact]
    public async Task Cleanup_under_a_newer_version_leaves_the_rows_to_that_release()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-isol-isol-isol", "lodash", "4.17.21"));
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "4.17.19")), Npm("package-lock.json", ("lodash", "4.17.19")));
        await h.RunAsync();
        await h.SecurityOverviewAsync();
        await SetVersionAsync(h, SecurityOverviewReadModel.Version + 1);
        var state = await StateAsync(h);

        await using (var db = h.TenantDb())
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var repository = await db.Repositories.SingleAsync(x => x.RepositoryId == r[0], Ct);
            repository.Lifecycle = RepositoryLifecycle.Deleting; repository.Revision++;
            db.RepositoryCleanupIntents.Add(new() { TenantId = h.Tenant, RepositoryId = r[0], FenceRevision = repository.Revision, RequestedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
        }
        await using (var db = DependencyProjectionTests.Db(h.Serving)) await DependencyCleanup.RemoveRepositoryAsync(db, h.Tenant, r[0], Ct);
        Assert.Equal(state, await StateAsync(h));
        await using (var db = h.TenantDb()) Assert.Equal([r[0], r[1]], await db.SecurityRepositories.Select(x => x.RepositoryId).OrderBy(x => x).ToArrayAsync(Ct));

        // The newer release's version is this one's from here on.
        await SetVersionAsync(h, SecurityOverviewReadModel.Version);
        Assert.Equal([$"{r[0]}"], await ReconcileAsync(h));
        await h.UpdateSecurityOverviewAsync(r[0]);
        await AssertModelAsync(h);
        await using (var db = h.TenantDb()) Assert.Equal([r[1]], await db.SecurityRepositories.Select(x => x.RepositoryId).ToArrayAsync(Ct));

        var missing = r[1] + 1_000;
        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO intelligence.security_repositories ("TenantId", "RepositoryId", "FindingsChangedAt") VALUES ({h.Tenant}, {missing}, NULL)
                """, Ct);
        Assert.Equal([$"{missing}"], await ReconcileAsync(h));
        await h.UpdateSecurityOverviewAsync(missing);
        await AssertModelAsync(h);
        await using (var db = h.TenantDb()) Assert.Equal([r[1]], await db.SecurityRepositories.Select(x => x.RepositoryId).ToArrayAsync(Ct));
    }

    private static async Task SetVersionAsync(VulnerabilityHarness h, int version)
    {
        await using var db = h.TenantDb();
        await db.SecurityWorkspaces.ExecuteUpdateAsync(u => u.SetProperty(x => x.Version, version), Ct);
    }

    // The rows the findings give: per counting repository its unresolved, undismissed findings by key and by severity and
    // directness, the workspace keys as their sums and the versions of the concrete keys; and a stamp equal to the newest
    // change of the findings for every repository the model holds, which every counting repository with such findings has.
    private static async Task AssertModelAsync(VulnerabilityHarness h)
    {
        VulnerabilityFinding[] findings;
        HashSet<long> counting;
        SecurityRepository[] stamps;
        await using (var db = h.SystemDb())
        {
            findings = await db.VulnerabilityFindings.IgnoreQueryFilters().AsNoTracking().Where(x => x.TenantId == h.Tenant).ToArrayAsync(Ct);
            counting = [.. await db.Repositories.IgnoreQueryFilters().Where(x => x.TenantId == h.Tenant && x.Lifecycle == RepositoryLifecycle.Active && x.GoneSince == null)
                .Select(x => x.RepositoryId).ToArrayAsync(Ct)];
            stamps = await db.SecurityRepositories.IgnoreQueryFilters().AsNoTracking().Where(x => x.TenantId == h.Tenant).ToArrayAsync(Ct);
        }
        var unresolved = findings.Where(x => counting.Contains(x.RepositoryId) && x.Detection != VulnerabilityDetection.Resolved && x.DismissalReason == null).ToArray();
        static bool Concrete(VulnerabilityFinding x) => x.Detection == VulnerabilityDetection.Affected && x.Origin is VulnerabilityOrigin.Installed or VulnerabilityOrigin.Declared;
        static int[] Ranks(IEnumerable<VulnerabilityFinding> x) => [.. Enumerable.Range(0, 6).Select(r => x.Count(f => f.SeverityRank == r))];
        var keys = unresolved.GroupBy(x => (x.RepositoryId, x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId)).Select(g =>
        {
            var open = g.Where(x => x.Detection == VulnerabilityDetection.Affected).ToArray();
            return new SecurityRepositoryKey
            {
                RepositoryId = g.Key.RepositoryId, Ecosystem = g.Key.Ecosystem, CanonicalName = g.Key.CanonicalName, Subject = g.Key.Subject, GroupId = g.Key.GroupId,
                PackageName = (open.Length > 0 ? open : [.. g]).Select(x => x.PackageName).Min(StringComparer.Ordinal)!, Open = open.Length,
                Uncertain = g.Count() - open.Length, OpenRanks = Ranks(open), ConcreteRanks = Ranks(g.Where(Concrete)), Concrete = g.Count(Concrete),
                Installed = open.Count(x => x.Origin == VulnerabilityOrigin.Installed), MaxRank = MaxRank(Ranks(open)), ConcreteMaxRank = MaxRank(Ranks(g.Where(Concrete)))
            };
        }).ToArray();
        var counts = unresolved.GroupBy(x => (x.RepositoryId, x.SeverityRank, Directness: x.IsDirect switch
            {
                true => DependencyDirectness.Direct, false => DependencyDirectness.Transitive, null => DependencyDirectness.Unknown
            }))
            .Select(g => new SecurityRepositorySeverityCount
            {
                RepositoryId = g.Key.RepositoryId, SeverityRank = g.Key.SeverityRank, Directness = g.Key.Directness,
                Open = g.Count(x => x.Detection == VulnerabilityDetection.Affected), Uncertain = g.Count(x => x.Detection == VulnerabilityDetection.Uncertain)
            });
        var workspace = keys.GroupBy(x => (x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId)).Select(g => new SecurityWorkspaceKey
        {
            Ecosystem = g.Key.Ecosystem, CanonicalName = g.Key.CanonicalName, Subject = g.Key.Subject, GroupId = g.Key.GroupId, Repositories = g.Count(x => x.Open > 0),
            Open = g.Sum(x => x.Open), Uncertain = g.Sum(x => x.Uncertain), OpenRanks = Sum(g.Select(x => x.OpenRanks)), ConcreteRanks = Sum(g.Select(x => x.ConcreteRanks)),
            Concrete = g.Sum(x => x.Concrete), Installed = g.Sum(x => x.Installed), MaxRank = MaxRank(Sum(g.Select(x => x.OpenRanks)))
        }).ToArray();
        var versions = workspace.Where(x => x.Concrete > 0).GroupBy(x => (x.Ecosystem, x.CanonicalName, x.Subject)).Select(g => new SecurityWorkspaceVersion
        {
            Ecosystem = g.Key.Ecosystem, CanonicalName = g.Key.CanonicalName, Subject = g.Key.Subject, ConcreteRanks = Sum(g.Select(x => x.ConcreteRanks)),
            ConcreteOpen = g.Sum(x => x.Concrete), ConcreteMaxRank = MaxRank(Sum(g.Select(x => x.ConcreteRanks))), Installed = g.Sum(x => x.Installed)
        });
        string[] expected = [.. keys.Select(Line), .. counts.Select(Line), .. workspace.Select(Line), .. versions.Select(Line)];
        Assert.Equal(expected.Order(StringComparer.Ordinal), await StateAsync(h));

        var latest = findings.GroupBy(x => x.RepositoryId).ToDictionary(g => g.Key, g => (DateTimeOffset?)g.Max(x => x.ChangedAt));
        Assert.All(stamps, x => Assert.True(counting.Contains(x.RepositoryId) && x.FindingsChangedAt == latest.GetValueOrDefault(x.RepositoryId),
            $"repository {x.RepositoryId} stamped {x.FindingsChangedAt}"));
        Assert.Subset(stamps.Select(x => x.RepositoryId).ToHashSet(), unresolved.Select(x => x.RepositoryId).ToHashSet());
    }

    private static int[] Sum(IEnumerable<int[]> ranks) => ranks.Aggregate(new int[6], (a, b) => [.. a.Zip(b, (x, y) => x + y)]);

    private static short MaxRank(int[] ranks) => (short)Array.FindLastIndex(ranks, x => x > 0);

    private static string Ranks(int[] ranks) => $"[{string.Join(',', ranks)}]";

    private static string Line(SecurityRepositoryKey x) =>
        $"key {x.RepositoryId} {(int)x.Ecosystem} {x.CanonicalName} {x.Subject} {x.GroupId} {x.PackageName} {x.Open} {x.Uncertain} {Ranks(x.OpenRanks)} {Ranks(x.ConcreteRanks)} {x.Concrete} {x.Installed} {x.MaxRank} {x.ConcreteMaxRank}";

    private static string Line(SecurityRepositorySeverityCount x) => $"count {x.RepositoryId} {x.SeverityRank} {(int)x.Directness} {x.Open} {x.Uncertain}";

    private static string Line(SecurityWorkspaceKey x) =>
        $"workspace {(int)x.Ecosystem} {x.CanonicalName} {x.Subject} {x.GroupId} {x.Repositories} {x.Open} {x.Uncertain} {Ranks(x.OpenRanks)} {Ranks(x.ConcreteRanks)} {x.Concrete} {x.Installed} {x.MaxRank}";

    private static string Line(SecurityWorkspaceVersion x) =>
        $"version {(int)x.Ecosystem} {x.CanonicalName} {x.Subject} {Ranks(x.ConcreteRanks)} {x.ConcreteOpen} {x.ConcreteMaxRank} {x.Installed}";

    // The tenant's key, count, workspace key and version rows, in ordinal order.
    private static async Task<string[]> StateAsync(VulnerabilityHarness h)
    {
        await using var db = h.TenantDb();
        return [.. new[]
            {
                (await db.SecurityRepositoryKeys.AsNoTracking().ToArrayAsync(Ct)).Select(Line), (await db.SecurityRepositoryCounts.AsNoTracking().ToArrayAsync(Ct)).Select(Line),
                (await db.SecurityWorkspaceKeys.AsNoTracking().ToArrayAsync(Ct)).Select(Line), (await db.SecurityWorkspaceVersions.AsNoTracking().ToArrayAsync(Ct)).Select(Line)
            }.SelectMany(x => x).Order(StringComparer.Ordinal)];
    }

    // The state after the rebuild job.
    private static async Task<string[]> RebuiltAsync(VulnerabilityHarness h)
    {
        Assert.Equal(JobResultKind.Completed, (await h.RebuildSecurityOverviewAsync()).Kind);
        await AssertModelAsync(h);
        return await StateAsync(h);
    }

    // Repositories whose update the reconciliation requests; the requests are then removed.
    private static async Task<string[]> ReconcileAsync(VulnerabilityHarness h)
    {
        await ClearRequestsAsync(h);
        await h.ReconcileSecurityOverviewAsync();
        var requested = (await h.RequestsAsync(SecurityOverviewReadModel.Definition)).Select(x => x.Key!).Order(StringComparer.Ordinal).ToArray();
        await ClearRequestsAsync(h);
        return requested;
    }

    // Tenants whose rebuild the reconciliation requests; the requests are then removed.
    private static async Task<Guid[]> RebuildRequestsAsync(VulnerabilityHarness h)
    {
        await ClearRequestsAsync(h);
        await h.ReconcileSecurityOverviewAsync();
        var tenants = (await h.RequestsAsync(SecurityOverviewReadModel.RebuildDefinition)).Select(x => x.Tenant!.Value).ToArray();
        await ClearRequestsAsync(h);
        return tenants;
    }

    private static async Task ClearRequestsAsync(VulnerabilityHarness h)
    {
        await h.Serving.Forge.Jobs.ClearAsync(SecurityOverviewReadModel.Definition, Ct);
        await h.Serving.Forge.Jobs.ClearAsync(SecurityOverviewReadModel.RebuildDefinition, Ct);
    }
}
