using System.Globalization;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Tests.Advisories;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using Corfedo.Work;
using Corfedo.Intelligence.Dependencies.Packages;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Intelligence.Tests.Vulnerabilities.VulnerabilityHarness;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies.Packages;

[Trait("Category", "Integration")]
public sealed class PackageDirectoryRollupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Installed instances collapse by version with their strongest directness (from IsDirect and from root requirements);
    // unresolved lockfile roots, manifest requirements their lockfile does not record (a Terraform module beside a lock that
    // records only providers) and action references are declared and action uses; local sources are none. A second run with
    // nothing changed writes nothing.
    [Fact]
    public async Task A_repository_uses_are_the_DependencyRows_grouping_of_its_included_build_and_a_rerun_changes_nothing()
    {
        await using var h = await CreateAsync();
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File("package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        evidence.Package(lockfile, "app", "1.0.0", sourceKind: DependencySourceKind.Local, isDirect: true);
        var lodash = evidence.Package(lockfile, "lodash", "4.17.21", location: "node_modules/lodash");
        evidence.Requirement(lockfile, "lodash", "^4.17.0", DependencyReferenceKind.Range, resolved: lodash);
        evidence.Package(lockfile, "minimist", "1.2.5", location: "node_modules/a/node_modules/minimist", isDirect: false);
        evidence.Package(lockfile, "minimist", "1.2.5", location: "node_modules/minimist");
        evidence.Package(lockfile, "chalk", "5.0.0", location: "node_modules/chalk", isDirect: true);
        evidence.Requirement(lockfile, "left-pad", "^1.3.0", DependencyReferenceKind.Range);
        evidence.Requirement(lockfile, "tools", "file:../tools", DependencyReferenceKind.Location, sourceKind: DependencySourceKind.Local);
        // An unresolved root requirement the lockfile installs is recorded, as are the covered manifest's names the lockfile has.
        evidence.Requirement(lockfile, "chalk", "^5.0.0", DependencyReferenceKind.Range);
        var root = evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(root, "lodash", "^4.17.0", DependencyReferenceKind.Range);
        evidence.Requirement(root, "optional-peer", "^2.0.0", DependencyReferenceKind.Range);
        var manifest = evidence.File("tools/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(manifest, "chalk", "^5.0.0", DependencyReferenceKind.Range);
        var workflow = evidence.File(".github/workflows/ci.yml", E.GithubActions, DependencyFileKind.Manifest, "github-actions-workflow");
        evidence.Requirement(workflow, "actions/checkout", "v4", DependencyReferenceKind.Symbolic);
        const string aws = "registry.terraform.io/hashicorp/aws";
        var terraformLock = evidence.File("infra/.terraform.lock.hcl", E.Terraform, DependencyFileKind.Lockfile, "terraform-lock");
        var provider = evidence.Package(terraformLock, aws, "5.39.1", source: "registry.terraform.io", isDirect: true);
        evidence.Requirement(terraformLock, aws, "~> 5.0", DependencyReferenceKind.Range, source: "registry.terraform.io", resolved: provider);
        var tf = evidence.File("infra/main.tf", E.Terraform, DependencyFileKind.Manifest, "terraform");
        evidence.Requirement(tf, aws, "~> 5.0", DependencyReferenceKind.Range, source: "registry.terraform.io");
        evidence.Requirement(tf, "terraform-aws-modules/vpc/aws", "~> 5.0", DependencyReferenceKind.Range);
        var r = await h.ServeRepositoriesAsync(evidence.Output(), Npm("package-lock.json", ("lodash", "4.17.21")));

        Assert.True(await UpdateAsync(h, r[0]));
        Assert.True(await UpdateAsync(h, r[1]));
        var uses = (await StateAsync(h)).Where(x => x.StartsWith("use ", StringComparison.Ordinal)).ToArray();
        Assert.Equal([.. await GroupingAsync(h, r[0]), .. await GroupingAsync(h, r[1])], uses);
        Assert.Equal(
        [
            $"use {r[0]} {(int)E.Npm} chalk 0 5.0.0 chalk 0 1", $"use {r[0]} {(int)E.Npm} chalk 1 ^5.0.0 chalk 0 1",
            $"use {r[0]} {(int)E.Npm} left-pad 1 ^1.3.0 left-pad 0 1", $"use {r[0]} {(int)E.Npm} lodash 0 4.17.21 lodash 0 1",
            $"use {r[0]} {(int)E.Npm} minimist 0 1.2.5 minimist 1 2", $"use {r[0]} {(int)E.Npm} optional-peer 1 ^2.0.0 optional-peer 0 1",
            $"use {r[0]} {(int)E.Terraform} {aws} 0 5.39.1 {aws} 0 1",
            $"use {r[0]} {(int)E.Terraform} terraform-aws-modules/vpc/aws 1 ~> 5.0 terraform-aws-modules/vpc/aws 0 1",
            $"use {r[0]} {(int)E.GithubActions} actions/checkout 2 v4 actions/checkout 0 1"
        ], uses.Where(x => x.StartsWith($"use {r[0]} ", StringComparison.Ordinal)));
        Assert.Contains($"package {(int)E.Npm} lodash lodash sparse [{r[0]},{r[1]}] 2 1 [4.17.21] 0 0 [0,0,0,0,0,0] -1", await StateAsync(h));

        var revision = await RevisionAsync(h);
        var before = await StateAsync(h);
        Assert.False(await UpdateAsync(h, r[0]));
        Assert.Equal(before, await StateAsync(h));
        Assert.Equal(revision, await RevisionAsync(h));
    }

    // A publish moves only the difference: versions and packages the repository stops using lose it, new ones gain it, and a
    // version's name falls back to the remaining uses' smallest when the use that held it leaves. The included build's
    // version is pruned before the update, which subtracts from the stored uses.
    [Fact]
    public async Task A_publish_moves_counts_sets_versions_newest_and_names_exactly_after_the_included_build_was_pruned()
    {
        await using var h = await CreateAsync();
        var r = await h.ServeRepositoriesAsync(Lockfiles(("lodash", "4.17.21"), ("minimist", "1.2.5"), ("PyYAML", "6.0")),
            Lockfiles(("lodash", "4.17.20"), ("pyyaml", "6.0")));
        foreach (var repository in r) await UpdateAsync(h, repository);
        var state = await StateAsync(h);
        Assert.Contains($"package {(int)E.Pypi} pyyaml PyYAML sparse [{r[0]},{r[1]}] 2 1 [6.0] 0 0 [0,0,0,0,0,0] -1", state);
        Assert.Contains($"version {(int)E.Pypi} pyyaml 0 6.0 PyYAML 1 2", state);

        var included = await IncludedAsync(h, r[0]);
        await h.ServeAsync(Lockfiles(("lodash", "4.17.22"), ("chalk", "5.0.0")));
        await using (var db = h.SystemDb()) await db.DependencyProjectionVersions.IgnoreQueryFilters().Where(x => x.BuildId == included).ExecuteDeleteAsync(Ct);
        Assert.True(await UpdateAsync(h, r[0]));

        state = await StateAsync(h);
        Assert.Equal(
        [
            $"package {(int)E.Npm} chalk chalk sparse [{r[0]}] 1 1 [5.0.0] 0 0 [0,0,0,0,0,0] -1",
            $"package {(int)E.Npm} lodash lodash sparse [{r[0]},{r[1]}] 2 2 [4.17.22,4.17.20] 0 0 [0,0,0,0,0,0] -1",
            $"package {(int)E.Pypi} pyyaml pyyaml sparse [{r[1]}] 1 1 [6.0] 0 0 [0,0,0,0,0,0] -1"
        ], state.Where(x => x.StartsWith("package ", StringComparison.Ordinal)));
        Assert.Equal(
        [
            $"version {(int)E.Npm} chalk 0 5.0.0 chalk 1 1", $"version {(int)E.Npm} lodash 0 4.17.20 lodash 1 1",
            $"version {(int)E.Npm} lodash 0 4.17.22 lodash 1 1", $"version {(int)E.Pypi} pyyaml 0 6.0 pyyaml 1 1"
        ], state.Where(x => x.StartsWith("version ", StringComparison.Ordinal)));
        Assert.Equal([.. await GroupingAsync(h, r[0]), .. await GroupingAsync(h, r[1])], state.Where(x => x.StartsWith("use ", StringComparison.Ordinal)));
        Assert.Equal(state, await RebuiltAsync(h));
    }

    // A set past the sparse limit becomes a bit string with the same members; when an ordinal reaches the set length, the
    // length grows and every bit string is extended, so the new ordinal is addressable. The rebuild keeps the ordinals,
    // chooses the same forms and finds the lowest free ordinal.
    [Fact]
    public async Task Sets_are_promoted_past_the_sparse_limit_and_grow_with_the_ordinals_and_the_rebuild_equals_them()
    {
        await using var h = await CreateAsync();
        await h.ServeAsync(Npm("package-lock.json", ("lodash", "4.17.21")));
        var clones = await h.CloneRepositoryAsync(DirectorySets.SparseLimit + 1);
        long[] repositories = [h.RepositoryId, .. clones[..^1]];
        foreach (var repository in repositories) await UpdateAsync(h, repository);
        var package = await PackageAsync(h, "lodash");
        Assert.Equal((DirectorySets.SparseLimit + 1, (int[]?)null, DirectorySets.Growth), (package.Repositories, package.Members, package.MemberBits!.Length));
        Assert.Equal(Enumerable.Range(0, DirectorySets.SparseLimit + 1), DirectorySets.Ordinals(null, package.MemberBits));

        await using (var db = h.TenantDb())
            await db.DependencyDirectories.ExecuteUpdateAsync(u => u.SetProperty(x => x.NextOrdinal, DirectorySets.Growth), Ct);
        await UpdateAsync(h, clones[^1]);
        await using (var db = h.TenantDb())
        {
            var directory = await db.DependencyDirectories.SingleAsync(Ct);
            Assert.Equal((DirectorySets.Growth + 1, 2 * DirectorySets.Growth), (directory.NextOrdinal, directory.SetLength));
            var last = clones[^1];
            Assert.Equal(DirectorySets.Growth, (await db.DependencyDirectoryRepositories.SingleAsync(x => x.RepositoryId == last, Ct)).Ordinal);
        }
        package = await PackageAsync(h, "lodash");
        Assert.Equal(2 * DirectorySets.Growth, package.MemberBits!.Length);
        Assert.Equal([.. Enumerable.Range(0, DirectorySets.SparseLimit + 1), DirectorySets.Growth], DirectorySets.Ordinals(null, package.MemberBits));

        var state = await StateAsync(h);
        Assert.Equal(state, await RebuiltAsync(h));
        await using (var db = h.TenantDb())
        {
            var directory = await db.DependencyDirectories.SingleAsync(Ct);
            Assert.Equal((DirectorySets.SparseLimit + 1, 2 * DirectorySets.Growth), (directory.NextOrdinal, directory.SetLength));
        }
    }

    // Dismissal and reopening request the repository's update, which moves the package's counts and rank and the
    // repository's own findings row.
    [Fact]
    public async Task Findings_dismissal_and_reopening_move_package_counts_and_rank_and_the_repository_contribution()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-gggg-gggg-gggg", "lodash", "4.17.21",
            severity: OsvFixtures.Cvss("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H")));
        await h.ServeAsync(Npm("package-lock.json", ("lodash", "4.17.19"), ("minimist", "1.2.5")));
        await h.RunAsync();
        var finding = Assert.Single(await h.FindingsAsync());
        Assert.Contains($"{h.RepositoryId}", (await h.RequestsAsync(PackageDirectoryRollup.Definition)).Select(x => x.Key));
        await UpdateAsync(h, h.RepositoryId);
        string Open(int open) => $"package {(int)E.Npm} lodash lodash sparse [{h.RepositoryId}] 1 1 [4.17.19] {open} 0 "
            + $"[{string.Join(',', Enumerable.Range(0, 6).Select(i => i == finding.SeverityRank && open > 0 ? 1 : 0))}] {(open > 0 ? finding.SeverityRank : -1)}";
        var contribution = $"finding {h.RepositoryId} {(int)E.Npm} lodash 1 0 [{string.Join(',', Enumerable.Range(0, 6).Select(i => i == finding.SeverityRank ? 1 : 0))}] {finding.SeverityRank}";
        Assert.True(finding.SeverityRank > 0);
        var state = await StateAsync(h);
        Assert.Contains(Open(1), state); Assert.Contains(contribution, state);

        await DeleteRequestsAsync(h);
        var dismissed = await h.DismissAsync(finding);
        Assert.Equal([$"{h.RepositoryId}"], (await h.RequestsAsync(PackageDirectoryRollup.Definition)).Select(x => x.Key));
        Assert.True(await UpdateAsync(h, h.RepositoryId));
        state = await StateAsync(h);
        Assert.Contains(Open(0), state); Assert.DoesNotContain(state, x => x.StartsWith("finding ", StringComparison.Ordinal));

        await DeleteRequestsAsync(h);
        await h.Serving.Forge.Gateway(false).InvokeAsync(new ReopenVulnerabilityFindingRequest
        { RepositoryId = h.RepositoryId, FindingId = finding.FindingId, ExpectedRevision = dismissed.Revision }, h.Serving.Forge.Identity.Authority, Ct);
        Assert.Equal([$"{h.RepositoryId}"], (await h.RequestsAsync(PackageDirectoryRollup.Definition)).Select(x => x.Key));
        Assert.True(await UpdateAsync(h, h.RepositoryId));
        state = await StateAsync(h);
        Assert.Contains(Open(1), state); Assert.Contains(contribution, state);
        Assert.Equal(state, await RebuiltAsync(h));
    }

    // Removal subtracts the repository's contribution and deletes its rows; the next repository takes its free ordinal. A
    // repository without a target gives its row and ordinal up as well.
    [Fact]
    public async Task Removal_empties_the_repository_contribution_and_frees_its_ordinal()
    {
        await using var h = await CreateAsync();
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "4.17.21")), Npm("package-lock.json", ("lodash", "4.17.21"), ("chalk", "5.0.0")),
            Npm("package-lock.json", ("minimist", "1.2.5")));
        await UpdateAsync(h, r[0]);
        var alone = await StateAsync(h);
        await UpdateAsync(h, r[1]);

        await using (var db = h.TenantDb())
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var repository = await db.Repositories.SingleAsync(x => x.RepositoryId == r[1], Ct);
            repository.Lifecycle = RepositoryLifecycle.Deleting; repository.Revision++;
            db.RepositoryCleanupIntents.Add(new() { TenantId = h.Tenant, RepositoryId = r[1], FenceRevision = repository.Revision, RequestedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
        }
        await using (var db = DependencyProjectionTests.Db(h.Serving)) await DependencyCleanup.RemoveRepositoryAsync(db, h.Tenant, r[1], Ct);
        Assert.Equal(alone, await StateAsync(h));

        Assert.Equal(1, await NextOrdinalAsync(h));

        await UpdateAsync(h, r[2]);
        await using (var check = h.TenantDb())
            Assert.Equal([(r[0], 0), (r[2], 1)], (await check.DependencyDirectoryRepositories.OrderBy(x => x.Ordinal).ToArrayAsync(Ct)).Select(x => (x.RepositoryId, x.Ordinal)));
        Assert.Equal(2, await NextOrdinalAsync(h));

        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""UPDATE catalog.repositories SET "GoneSince" = now() WHERE "RepositoryId" = {r[0]}""", Ct);
        Assert.True(await UpdateAsync(h, r[0]));
        await using (var check = h.TenantDb())
            Assert.Equal([r[2]], await check.DependencyDirectoryRepositories.Select(x => x.RepositoryId).ToArrayAsync(Ct));
        Assert.Equal(0, await NextOrdinalAsync(h));
        Assert.DoesNotContain(await StateAsync(h), x => x.Contains("lodash", StringComparison.Ordinal));
    }

    // A repository's gaps are those of its included build: files not parsed in any ecosystem, and manifests no lockfile owns
    // only in ecosystems with a lockfile format (npm and PyPI here, not Maven or Go). They follow a publish and leave with the
    // repository's included build.
    [Fact]
    public async Task Gaps_are_those_of_the_included_build_and_leave_with_it()
    {
        await using var h = await CreateAsync();
        var evidence = new EvidenceBuilder();
        evidence.File("package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        evidence.File("broken/package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock", DependencyFileOutcome.Malformed);
        evidence.File("web/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.File("tools/requirements.txt", E.Pypi, DependencyFileKind.Manifest, "requirements-txt");
        evidence.File("pom.xml", E.Maven, DependencyFileKind.Manifest, "maven-pom");
        evidence.File("go.mod", E.Go, DependencyFileKind.Manifest, "go-mod");
        var r = await h.ServeRepositoriesAsync(evidence.Output());

        await UpdateAsync(h, r[0]);
        Assert.Equal([(E.Npm, DependencyCoverageGap.FilesNotParsed, 1), (E.Npm, DependencyCoverageGap.OwnershipNotEstablished, 1),
            (E.Pypi, DependencyCoverageGap.ManifestsWithoutLockfile, 1)], await GapsAsync(h, r[0]));

        await RepublishAsync(h, r[0], Npm("package-lock.json", ("lodash", "4.17.21")));
        Assert.Empty(await GapsAsync(h, r[0]));

        await RepublishAsync(h, r[0], evidence.Output());
        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""UPDATE catalog.repositories SET "GoneSince" = now() WHERE "RepositoryId" = {r[0]}""", Ct);
        Assert.True(await UpdateAsync(h, r[0]));
        Assert.Empty(await GapsAsync(h, r[0]));
    }

    // The reconciliation requests repositories whose included build is not their target (a new serving build, a repository
    // gone from its forge) and whose findings changed after they were included, and nothing else.
    [Fact]
    public async Task Reconciliation_requests_repositories_with_a_stale_build_or_stale_findings()
    {
        await using var h = await CreateAsync();
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "4.17.21")), Npm("package-lock.json", ("chalk", "5.0.0")),
            Npm("package-lock.json", ("minimist", "1.2.5")), Npm("package-lock.json", ("left-pad", "1.3.0")));
        foreach (var repository in r) await UpdateAsync(h, repository);
        Assert.Empty(await ReconcileAsync(h));

        await h.ServeAsync(Npm("package-lock.json", ("lodash", "4.17.22")));
        await using (var db = h.SystemDb())
        {
            await db.Database.ExecuteSqlAsync($"""UPDATE catalog.repositories SET "GoneSince" = now() WHERE "RepositoryId" = {r[1]}""", Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO intelligence.dependency_directory_findings ("TenantId", "RepositoryId", "Ecosystem", "CanonicalName", "Open", "Uncertain", "RankCounts", "MaxRank")
                VALUES ({h.Tenant}, {r[2]}, {(int)E.Npm}, 'minimist', 1, 0, ARRAY[1, 0, 0, 0, 0, 0], 0)
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_directory_repositories SET "FindingsIncludedAt" = now() WHERE "RepositoryId" = {r[2]}
                """, Ct);
        }
        Assert.Equal([$"{r[0]}", $"{r[1]}", $"{r[2]}"], await ReconcileAsync(h));
    }

    // A version keeps the smallest of its uses' names (PyPI names that differ in case) with the number of uses holding it: a
    // use renamed to it joins the holders, a use renamed away leaves them, and when the last holder stops using the version
    // the next name takes over with its own count. Every step is stable on a second run and equals the rebuild.
    [Fact]
    public async Task Version_names_keep_the_smallest_name_and_its_holders_through_renames_and_departures()
    {
        await using var h = await CreateAsync();
        var r = await h.ServeRepositoriesAsync(Lockfiles(("PyYAML", "6.0")), Lockfiles(("pyyaml", "6.0")), Lockfiles(("pyyaml", "6.0")),
            Lockfiles(("PyYaml", "6.0")));
        foreach (var repository in r) await UpdateAsync(h, repository);
        static string Version(string name, int uses, int repositories) => $"version {(int)E.Pypi} pyyaml 0 6.0 {name} {uses} {repositories}";
        Assert.Contains(Version("PyYAML", 1, 4), await StateAsync(h));

        await RepublishAsync(h, r[3], Lockfiles(("PyYAML", "6.0")));
        Assert.Contains(Version("PyYAML", 2, 4), await StateAsync(h));
        await RepublishAsync(h, r[0], Lockfiles(("pyyaml", "6.0")));
        Assert.Contains(Version("PyYAML", 1, 4), await StateAsync(h));
        var state = await StateAsync(h);
        Assert.Equal(state, await RebuiltAsync(h));

        await RepublishAsync(h, r[3], Lockfiles(("PyYAML", "6.0.1")));
        state = await StateAsync(h);
        Assert.Contains(Version("pyyaml", 3, 3), state);
        Assert.Contains($"version {(int)E.Pypi} pyyaml 0 6.0.1 PyYAML 1 1", state);
        Assert.Equal(state, await RebuiltAsync(h));
    }

    // Every repository holding the same name is counted, and one of them leaving keeps the name without reading the uses
    // again: a smaller name planted in another repository's stored use stays unseen.
    [Fact]
    public async Task Identical_names_in_many_repositories_are_counted_and_a_departure_reads_no_uses()
    {
        await using var h = await CreateAsync();
        await h.ServeAsync(Npm("package-lock.json", ("lodash", "4.17.21")));
        long[] r = [h.RepositoryId, .. await h.CloneRepositoryAsync(5)];
        foreach (var repository in r) await UpdateAsync(h, repository);
        Assert.Contains($"version {(int)E.Npm} lodash 0 4.17.21 lodash 6 6", await StateAsync(h));

        await PlantNameAsync(h, r[5], "Lodash");
        await RepublishAsync(h, r[0], Npm("package-lock.json", ("lodash", "4.17.22")));
        Assert.Contains($"version {(int)E.Npm} lodash 0 4.17.21 lodash 5 5", await StateAsync(h));
        await PlantNameAsync(h, r[5], "lodash");
        var state = await StateAsync(h);
        Assert.Equal(state, await RebuiltAsync(h));
    }

    // Newest orders installed versions by the ecosystem's version order, in which 1.10.0 is newer than 1.9.0 although it
    // sorts before it ordinally; the rebuild computes the same.
    [Fact]
    public async Task Newest_follows_the_version_order_where_it_differs_from_the_ordinal_order()
    {
        await using var h = await CreateAsync();
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("lodash", "1.9.0")), Npm("package-lock.json", ("lodash", "1.10.0")),
            Npm("package-lock.json", ("lodash", "1.2.0")), Npm("package-lock.json", ("lodash", "1.10.0-beta.1")));
        foreach (var repository in r) await UpdateAsync(h, repository);
        var state = await StateAsync(h);
        Assert.Contains($"package {(int)E.Npm} lodash lodash sparse [{string.Join(',', r)}] 4 4 [1.10.0,1.10.0-beta.1,1.9.0] 0 0 [0,0,0,0,0,0] -1", state);
        Assert.Equal(state, await RebuiltAsync(h));
    }

    // An update or a rebuild that cannot get the directory row while a rebuild's recompute holds it requests itself again and
    // completes, so it uses up no attempts; once the row is free, the requested run includes the repository.
    [Fact]
    public async Task An_update_or_rebuild_waiting_for_the_directory_row_is_requested_again_instead_of_failing()
    {
        await using var h = await CreateAsync();
        await h.ServeAsync(Npm("package-lock.json", ("lodash", "4.17.21")));
        await using (var db = h.TenantDb())
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO intelligence.dependency_directories ("TenantId", "Revision", "NextOrdinal", "SetLength", "Grouping", "RebuildRequestedRevision",
                    "RebuildConvergedRevision")
                VALUES ({h.Tenant}, 0, 0, {DirectorySets.Growth}, {PackageDirectoryRollup.GroupingVersion}, 1, 0)
                """, Ct);
        await DeleteRequestsAsync(h);

        await using (var holder = h.TenantDb())
        await using (var rebuild = await holder.Database.BeginTransactionAsync(Ct))
        {
            await holder.Database.ExecuteSqlAsync($"""SELECT 1 FROM intelligence.dependency_directories WHERE "TenantId" = {h.Tenant} FOR UPDATE""", Ct);
            Assert.Equal(JobResultKind.Completed, (await ExecuteAsync(h)).Kind);
            Assert.Equal(JobResultKind.Completed, (await RebuildAsync(h)).Kind);
        }
        Assert.Equal([(h.Tenant, $"{h.RepositoryId}")], await h.RequestsAsync(PackageDirectoryRollup.Definition));
        Assert.Equal([(h.Tenant, $"{h.Tenant:D}")], await h.RequestsAsync(PackageDirectoryRollup.RebuildDefinition));
        await using (var db = h.TenantDb()) Assert.Empty(await db.DependencyDirectoryRepositories.ToArrayAsync(Ct));

        Assert.Equal(JobResultKind.Completed, (await ExecuteAsync(h)).Kind);
        await using var check = h.TenantDb();
        Assert.NotNull((await check.DependencyDirectoryRepositories.SingleAsync(Ct)).IncludedBuildId);
    }

    // The reconciliation requests the rebuild of a tenant without repositories, which leaves its directory empty.
    [Fact]
    public async Task A_requested_rebuild_of_a_tenant_without_repositories_empties_its_directory()
    {
        await using var h = await CreateAsync();
        var empty = Guid.NewGuid();
        await using (var db = h.SystemDb())
        {
            db.Tenants.Add(new() { TenantId = empty, Name = "Empty", Slug = "empty-directory" });
            await db.SaveChangesAsync(Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO intelligence.dependency_directories ("TenantId", "Revision", "NextOrdinal", "SetLength", "Grouping", "RebuildRequestedRevision",
                    "RebuildConvergedRevision")
                VALUES ({empty}, 4, 3, {DirectorySets.Growth}, {PackageDirectoryRollup.GroupingVersion}, 2, 1)
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO intelligence.dependency_workspace_packages ("TenantId", "Ecosystem", "CanonicalName", "Name", "Repositories", "Versions", "Newest",
                    "Open", "Uncertain", "RankCounts", "MaxRank")
                VALUES ({empty}, {(int)E.Npm}, 'lodash', 'lodash', 0, 0, ARRAY[]::character varying[], 1, 0, ARRAY[1, 0, 0, 0, 0, 0], 0)
                """, Ct);
        }

        Assert.Empty(await ReconcileAsync(h));
        Assert.Equal([empty], await RebuildRequestsAsync(h));
        Assert.Equal(JobResultKind.Completed, (await RebuildAsync(h, empty)).Kind);
        await using var check = h.SystemDb();
        var directory = await check.DependencyDirectories.IgnoreQueryFilters().SingleAsync(x => x.TenantId == empty, Ct);
        Assert.Equal((2L, (long?)null, 0, DirectorySets.Growth, 5L),
            (directory.RebuildConvergedRevision, directory.RebuildClaimedRevision, directory.NextOrdinal, directory.SetLength, directory.Revision));
        Assert.False(await check.DependencyWorkspacePackages.IgnoreQueryFilters().AnyAsync(x => x.TenantId == empty, Ct));
        Assert.Empty(await RebuildRequestsAsync(h));
    }

    // A rebuild regroups every repository from its target build's evidence and recomputes the workspace rows, so it repairs
    // missing and wrong uses, counts and findings sums and equals the state the updates maintain.
    [Fact]
    public async Task A_rebuild_repairs_a_drifted_directory_to_the_state_the_updates_maintain()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-hhhh-hhhh-hhhh", "minimist", "1.2.6"));
        var r = await h.ServeRepositoriesAsync(Lockfiles(("lodash", "4.17.21"), ("minimist", "1.2.5")), Lockfiles(("lodash", "4.17.21"), ("PyYAML", "6.0")),
            Lockfiles(("pyyaml", "6.0"), ("chalk", "5.0.0")));
        await h.RunAsync();
        foreach (var repository in r) await UpdateAsync(h, repository);
        var state = await StateAsync(h);
        Assert.Contains(state, x => x.StartsWith("finding ", StringComparison.Ordinal));

        await using (var db = h.TenantDb())
        {
            await db.DependencyDirectoryUses.Where(x => x.RepositoryId == r[2]).ExecuteDeleteAsync(Ct);
            await db.DependencyDirectoryUses.Where(x => x.RepositoryId == r[1] && x.CanonicalName == "lodash").ExecuteUpdateAsync(u => u.SetProperty(x => x.Name, "Lodash"), Ct);
            await db.DependencyWorkspacePackages.ExecuteUpdateAsync(u => u.SetProperty(x => x.Open, 7).SetProperty(x => x.Versions, 9), Ct);
            await db.DependencyWorkspaceVersions.Where(x => x.CanonicalName == "chalk").ExecuteDeleteAsync(Ct);
            await db.DependencyDirectoryFindings.ExecuteDeleteAsync(Ct);
        }
        Assert.NotEqual(state, await StateAsync(h));
        Assert.Equal(state, await RebuiltAsync(h));
        foreach (var repository in r)
            Assert.Equal(await GroupingAsync(h, repository), (await StateAsync(h)).Where(x => x.StartsWith($"use {repository} ", StringComparison.Ordinal)));
    }

    // Batches commit separately: a rebuild interrupted after a batch continues after its last repository, and an update of a
    // repository the rebuild already walked runs between the batches. The result equals a rebuild run at once.
    [Fact]
    public async Task An_interrupted_rebuild_resumes_after_its_last_batch_and_updates_run_between_batches()
    {
        await using var h = await CreateAsync();
        var r = await h.ServeRepositoriesAsync(Lockfiles(("lodash", "4.17.21")), Lockfiles(("lodash", "4.17.20"), ("PyYAML", "6.0")),
            Lockfiles(("pyyaml", "6.0"), ("chalk", "5.0.0")));
        foreach (var repository in r) await UpdateAsync(h, repository);
        await using (var db = h.TenantDb())
        {
            await db.DependencyDirectoryUses.Where(x => x.RepositoryId == r[2]).ExecuteDeleteAsync(Ct);
            await db.DependencyDirectories.ExecuteUpdateAsync(u => u.SetProperty(x => x.RebuildRequestedRevision, 1), Ct);
        }

        await using var job = await DependencyProjectionTests.RunningJobAsync(h.Serving);
        await using (var db = DependencyProjectionTests.Db(h.Serving))
        {
            Assert.True(await PackageDirectoryRollup.StartRebuildAsync(db, job.Run, h.Tenant, Ct));
            Assert.True(await PackageDirectoryRollup.RecomputeAsync(db, job.Run, h.Tenant, PackageDirectoryRollup.RecomputeDeadline, Ct));
            Assert.Equal(PackageDirectoryRollup.RebuildProgress.Regrouping, await PackageDirectoryRollup.RegroupBatchAsync(db, job.Run, h.Tenant, 1, Ct));
        }
        var after = (await DirectoryAsync(h)).RebuildAfter;
        Assert.Equal(r[0], after);
        await using (var db = DependencyProjectionTests.Db(h.Serving)) Assert.True(await PackageDirectoryRollup.StartRebuildAsync(db, job.Run, h.Tenant, Ct));
        Assert.Equal(after, (await DirectoryAsync(h)).RebuildAfter);

        await RepublishAsync(h, r[0], Lockfiles(("lodash", "4.17.22")));
        Assert.Equal(JobResultKind.Completed, (await RebuildAsync(h)).Kind);
        var directory = await DirectoryAsync(h);
        Assert.Equal((1L, (long?)null, (int?)null, (long?)null), (directory.RebuildConvergedRevision, directory.RebuildClaimedRevision, directory.RebuildGrouping,
            directory.RebuildAfter));
        var state = await StateAsync(h);
        foreach (var repository in r)
            Assert.Equal(await GroupingAsync(h, repository), state.Where(x => x.StartsWith($"use {repository} ", StringComparison.Ordinal)));
        Assert.Contains($"package {(int)E.Npm} lodash lodash sparse [{r[0]},{r[1]}] 2 2 [4.17.22,4.17.20] 0 0 [0,0,0,0,0,0] -1", state);
        Assert.Equal(state, await RebuiltAsync(h));
    }

    // A directory grouped with an older version is rebuilt; a rebuild running under an older version starts over; a directory
    // a newer release grouped or rebuilds is left to it.
    [Fact]
    public async Task The_grouping_version_requests_rebuilds_and_restarts_or_leaves_running_ones()
    {
        await using var h = await CreateAsync();
        var r = await h.ServeRepositoriesAsync(Lockfiles(("lodash", "4.17.21")), Lockfiles(("chalk", "5.0.0")));
        foreach (var repository in r) await UpdateAsync(h, repository);
        Assert.Empty(await RebuildRequestsAsync(h));

        await SetDirectoryAsync(h, PackageDirectoryRollup.GroupingVersion - 1, null, null);
        Assert.Equal([h.Tenant], await RebuildRequestsAsync(h));
        Assert.Equal(JobResultKind.Completed, (await RebuildAsync(h)).Kind);
        Assert.Equal((PackageDirectoryRollup.GroupingVersion, (int?)null), ((await DirectoryAsync(h)).Grouping, (await DirectoryAsync(h)).RebuildGrouping));
        Assert.Empty(await RebuildRequestsAsync(h));

        await using var job = await DependencyProjectionTests.RunningJobAsync(h.Serving);
        await SetDirectoryAsync(h, PackageDirectoryRollup.GroupingVersion, PackageDirectoryRollup.GroupingVersion - 1, r[1]);
        Assert.Equal([h.Tenant], await RebuildRequestsAsync(h));
        await using (var db = DependencyProjectionTests.Db(h.Serving)) Assert.True(await PackageDirectoryRollup.StartRebuildAsync(db, job.Run, h.Tenant, Ct));
        Assert.Equal((PackageDirectoryRollup.GroupingVersion, (long?)null), ((await DirectoryAsync(h)).RebuildGrouping, (await DirectoryAsync(h)).RebuildAfter));

        await SetDirectoryAsync(h, PackageDirectoryRollup.GroupingVersion, PackageDirectoryRollup.GroupingVersion + 1, r[0]);
        await using (var db = DependencyProjectionTests.Db(h.Serving)) Assert.False(await PackageDirectoryRollup.StartRebuildAsync(db, job.Run, h.Tenant, Ct));
        await SetDirectoryAsync(h, PackageDirectoryRollup.GroupingVersion + 1, null, null);
        await using (var db = DependencyProjectionTests.Db(h.Serving)) Assert.False(await PackageDirectoryRollup.StartRebuildAsync(db, job.Run, h.Tenant, Ct));
        Assert.Equal(PackageDirectoryRollup.GroupingVersion + 1, (await DirectoryAsync(h)).Grouping);
    }

    // A recompute that reaches its deadline rolls back and records the failure; the walk still regroups and finishes the
    // rebuild without a retry or a new request. The next rebuild whose recompute finishes clears the failure.
    [Fact]
    public async Task A_recompute_past_its_deadline_records_the_failure_and_is_not_retried()
    {
        await using var h = await CreateAsync();
        var r = await h.ServeRepositoriesAsync(Lockfiles(("lodash", "4.17.21")), Lockfiles(("chalk", "5.0.0")));
        foreach (var repository in r) await UpdateAsync(h, repository);
        var state = await StateAsync(h);
        await using (var db = h.TenantDb()) await db.DependencyDirectories.ExecuteUpdateAsync(u => u.SetProperty(x => x.RebuildRequestedRevision, 1), Ct);
        await DeleteRequestsAsync(h);

        await using var job = await DependencyProjectionTests.RunningJobAsync(h.Serving);
        await using (var db = DependencyProjectionTests.Db(h.Serving))
        {
            Assert.True(await PackageDirectoryRollup.StartRebuildAsync(db, job.Run, h.Tenant, Ct));
            Assert.True(await PackageDirectoryRollup.RecomputeAsync(db, job.Run, h.Tenant, TimeSpan.FromTicks(1), Ct));
        }
        var directory = await DirectoryAsync(h);
        Assert.NotNull(directory.RebuildFailedAt);
        Assert.Contains("deadline", directory.RebuildError ?? "", StringComparison.Ordinal);
        Assert.Equal(0L, directory.RebuildAfter);
        Assert.Equal(JobResultKind.Completed, (await RebuildAsync(h)).Kind);
        directory = await DirectoryAsync(h);
        Assert.NotNull(directory.RebuildFailedAt);
        Assert.Equal((1L, (long?)null, (int?)null, (long?)null, PackageDirectoryRollup.GroupingVersion), (directory.RebuildConvergedRevision,
            directory.RebuildClaimedRevision, directory.RebuildGrouping, directory.RebuildAfter, directory.Grouping));
        Assert.Equal(state, await StateAsync(h));
        Assert.Empty(await RebuildRequestsAsync(h));

        Assert.Equal(state, await RebuiltAsync(h));
        directory = await DirectoryAsync(h);
        Assert.Equal(((DateTimeOffset?)null, (string?)null), (directory.RebuildFailedAt, directory.RebuildError));
    }

    private static async Task<(E, DependencyCoverageGap, int)[]> GapsAsync(VulnerabilityHarness h, long repository)
    {
        await using var db = h.TenantDb();
        return [.. (await db.DependencyDirectoryGaps.Where(x => x.RepositoryId == repository).OrderBy(x => x.Ecosystem).ThenBy(x => x.Kind).ToArrayAsync(Ct))
            .Select(x => (x.Ecosystem, x.Kind, x.Files))];
    }

    private static async Task<bool> UpdateAsync(VulnerabilityHarness h, long repository)
    {
        await using var db = DependencyProjectionTests.Db(h.Serving);
        await using var job = await DependencyProjectionTests.RunningJobAsync(h.Serving);
        return await PackageDirectoryRollup.UpdateAsync(db, job.Run, h.Tenant, repository, Ct);
    }

    // Replaces the evidence of the repository's serving build and updates it; the update compares the stored uses with the
    // target build's evidence, so the included build is cleared first. A second run changes nothing.
    private static async Task RepublishAsync(VulnerabilityHarness h, long repository, DependencyProjectionOutput output)
    {
        await h.ReplaceEvidenceAsync(repository, output);
        await using (var db = h.TenantDb())
            await db.DependencyDirectoryRepositories.Where(x => x.RepositoryId == repository)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.IncludedBuildId, (Guid?)null), Ct);
        Assert.True(await UpdateAsync(h, repository));
        var state = await StateAsync(h);
        var revision = await RevisionAsync(h);
        Assert.False(await UpdateAsync(h, repository));
        Assert.Equal(state, await StateAsync(h));
        Assert.Equal(revision, await RevisionAsync(h));
    }

    // Sets the name of the repository's stored uses of lodash.
    private static async Task PlantNameAsync(VulnerabilityHarness h, long repository, string name)
    {
        await using var db = h.TenantDb();
        await db.DependencyDirectoryUses.Where(x => x.RepositoryId == repository && x.CanonicalName == "lodash")
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Name, name), Ct);
    }

    private static async Task<JobResult> ExecuteAsync(VulnerabilityHarness h)
    {
        await using var db = DependencyProjectionTests.Db(h.Serving);
        await using var job = await DependencyProjectionTests.RunningJobAsync(h.Serving);
        return (await new PackageDirectoryExecutor(db, h.Serving.Forge.Jobs.Operations).RunAsync(new() { RepositoryId = h.RepositoryId },
            job.Run, Ct)).Result!;
    }

    // The state after an operator's rebuild, run by the rebuild job.
    private static async Task<string[]> RebuiltAsync(VulnerabilityHarness h)
    {
        await using (var db = h.TenantDb())
            await db.DependencyDirectories.ExecuteUpdateAsync(u => u.SetProperty(x => x.RebuildRequestedRevision, x => x.RebuildRequestedRevision + 1), Ct);
        Assert.Equal(JobResultKind.Completed, (await RebuildAsync(h)).Kind);
        var directory = await DirectoryAsync(h);
        Assert.Equal((directory.RebuildRequestedRevision, (long?)null, (DateTimeOffset?)null), (directory.RebuildConvergedRevision, directory.RebuildAfter,
            directory.RebuildFailedAt));
        return await StateAsync(h);
    }

    private static async Task<JobResult> RebuildAsync(VulnerabilityHarness h, Guid? tenant = null)
    {
        await using var job = await DependencyProjectionTests.HoldAsync(h.Serving, tenant ?? h.Tenant);
        await using var db = DependencyProjectionTests.Db(h.Serving, tenant);
        return (await new PackageDirectoryRebuildExecutor(db, h.Serving.Forge.Jobs.Operations).RunAsync(new(), job.Run, Ct)).Result!;
    }

    // Tenants whose rebuild the reconciliation requests; the requests are then removed.
    private static async Task<Guid[]> RebuildRequestsAsync(VulnerabilityHarness h)
    {
        await ReconcileAsync(h);
        var tenants = (await h.RequestsAsync(PackageDirectoryRollup.RebuildDefinition)).Select(x => x.Tenant!.Value).ToArray();
        await DeleteRequestsAsync(h);
        return tenants;
    }

    private static async Task<DependencyDirectory> DirectoryAsync(VulnerabilityHarness h)
    {
        await using var db = h.TenantDb();
        return await db.DependencyDirectories.AsNoTracking().SingleAsync(Ct);
    }

    private static async Task<int> NextOrdinalAsync(VulnerabilityHarness h) => (await DirectoryAsync(h)).NextOrdinal;

    private static async Task SetDirectoryAsync(VulnerabilityHarness h, int grouping, int? rebuildGrouping, long? rebuildAfter)
    {
        await using var db = h.TenantDb();
        await db.DependencyDirectories.ExecuteUpdateAsync(u => u.SetProperty(x => x.Grouping, grouping).SetProperty(x => x.RebuildGrouping, rebuildGrouping)
            .SetProperty(x => x.RebuildAfter, rebuildAfter).SetProperty(x => x.RebuildClaimedRevision, x => rebuildGrouping == null ? null : x.RebuildRequestedRevision), Ct);
    }

    // Scheduled directory requests after the reconciliation, by repository; the requests are then removed.
    private static async Task<string[]> ReconcileAsync(VulnerabilityHarness h)
    {
        await DeleteRequestsAsync(h);
        await using (var db = h.SystemDb())
        await using (var job = await DependencyProjectionTests.HoldAsync(h.Serving, null))
            Assert.Equal(JobResultKind.Completed, (await new PackageDirectoryReconciliationExecutor(db, h.Serving.Forge.Jobs.Operations).RunAsync(new(),
                job.Run, Ct)).Result!.Kind);
        return [.. (await h.RequestsAsync(PackageDirectoryRollup.Definition)).Select(x => x.Key!).Order(StringComparer.Ordinal)];
    }

    private static async Task DeleteRequestsAsync(VulnerabilityHarness h)
    {
        await h.Serving.Forge.Jobs.ClearAsync(PackageDirectoryRollup.Definition, Ct);
        await h.Serving.Forge.Jobs.ClearAsync(PackageDirectoryRollup.RebuildDefinition, Ct);
    }

    private static async Task<long> RevisionAsync(VulnerabilityHarness h)
    {
        await using var db = h.TenantDb();
        return (await db.DependencyDirectories.SingleAsync(Ct)).Revision;
    }

    private static async Task<Guid> IncludedAsync(VulnerabilityHarness h, long repository)
    {
        await using var db = h.TenantDb();
        return (await db.DependencyDirectoryRepositories.SingleAsync(x => x.RepositoryId == repository, Ct)).IncludedBuildId!.Value;
    }

    private static async Task<DependencyWorkspacePackage> PackageAsync(VulnerabilityHarness h, string name)
    {
        await using var db = h.TenantDb();
        return await db.DependencyWorkspacePackages.AsNoTracking().SingleAsync(x => x.CanonicalName == name, Ct);
    }

    // npm and PyPI lockfiles with the given packages, all direct; names with an upper-case letter go to PyPI.
    private static DependencyProjectionOutput Lockfiles(params (string Name, string Version)[] packages)
    {
        var evidence = new EvidenceBuilder();
        var npm = evidence.File("package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        var pypi = evidence.File("poetry.lock", E.Pypi, DependencyFileKind.Lockfile, "poetry-lock");
        foreach (var (name, version) in packages)
            evidence.Package(name.Equals("pyyaml", StringComparison.OrdinalIgnoreCase) ? pypi : npm, name, version, isDirect: true);
        return evidence.Output();
    }

    // The tenant's directory as sorted lines, with repository IDs in place of ordinals.
    private static async Task<string[]> StateAsync(VulnerabilityHarness h)
    {
        await using var db = h.TenantDb();
        var repositories = await db.DependencyDirectoryRepositories.AsNoTracking().ToArrayAsync(Ct);
        var ids = repositories.ToDictionary(x => x.Ordinal, x => x.RepositoryId);
        static string List<T>(IEnumerable<T> items) => "[" + string.Join(',', items) + "]";
        var lines = repositories.Select(x => $"repository {x.RepositoryId} {x.IncludedBuildId} {x.FindingsIncludedAt?.ToString("O", CultureInfo.InvariantCulture)}")
            .Concat((await db.DependencyDirectoryUses.AsNoTracking().ToArrayAsync(Ct)).Select(Line))
            .Concat((await db.DependencyWorkspacePackages.AsNoTracking().ToArrayAsync(Ct)).Select(x =>
                $"package {(int)x.Ecosystem} {x.CanonicalName} {x.Name} {(x.MemberBits is null ? "sparse" : "dense")} "
                + $"{List(DirectorySets.Ordinals(x.Members, x.MemberBits).Select(o => ids[o]).Order())} {x.Repositories} {x.Versions} {List(x.Newest)} "
                + $"{x.Open} {x.Uncertain} {List(x.RankCounts)} {x.MaxRank}"))
            .Concat((await db.DependencyWorkspaceVersions.AsNoTracking().ToArrayAsync(Ct)).Select(x =>
                $"version {(int)x.Ecosystem} {x.CanonicalName} {(int)x.Origin} {x.Text} {x.Name} {x.NameUses} {x.Repositories}"))
            .Concat((await db.DependencyDirectoryFindings.AsNoTracking().ToArrayAsync(Ct)).Select(x =>
                $"finding {x.RepositoryId} {(int)x.Ecosystem} {x.CanonicalName} {x.Open} {x.Uncertain} {List(x.RankCounts)} {x.MaxRank}"));
        return [.. lines.Order(StringComparer.Ordinal)];
    }

    private static string Line(DependencyDirectoryUse x) =>
        $"use {x.RepositoryId} {(int)x.Ecosystem} {x.CanonicalName} {(int)x.Origin} {x.Text} {x.Name} {(int)x.Directness} {x.Instances}";

    // The repository's uses as DependencyRows defines them, from its included build's evidence.
    private static async Task<string[]> GroupingAsync(VulnerabilityHarness h, long repository)
    {
        var build = await IncludedAsync(h, repository);
        await using var db = h.TenantDb();
        var packages = await db.DependencyPackages.AsNoTracking().Where(x => x.BuildId == build).ToArrayAsync(Ct);
        var requirements = await db.DependencyRequirements.AsNoTracking().Where(x => x.BuildId == build).ToArrayAsync(Ct);
        var installed = packages.Where(x => DependencyRows.Inventory(x.SourceKind))
            .Select(x => (x.Ecosystem, x.CanonicalName, Origin: PackageOrigin.Installed, Text: x.Version, x.Name, x.Directness));
        var declared = requirements.Where(x => x.FromPackageOrdinal is null)
            .Select(x => (Row: x, Origin: DependencyRows.Origin(x)))
            .Where(x => x.Origin is not null)
            .Select(x => (x.Row.Ecosystem, x.Row.CanonicalName, Origin: (PackageOrigin)x.Origin!.Value, Text: x.Row.Constraint, x.Row.Name, Directness: DependencyDirectness.Direct));
        return [.. installed.Concat(declared).GroupBy(x => (x.Ecosystem, x.CanonicalName, x.Origin, x.Text)).Select(g => Line(new()
        {
            RepositoryId = repository, Ecosystem = g.Key.Ecosystem, CanonicalName = g.Key.CanonicalName, Origin = g.Key.Origin, Text = g.Key.Text,
            Name = g.Select(x => x.Name).Min(StringComparer.Ordinal)!, Directness = g.Min(x => x.Directness), Instances = g.Count()
        })).Order(StringComparer.Ordinal)];
    }
}
