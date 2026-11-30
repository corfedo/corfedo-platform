using Corfedo.Contracts.Dependencies;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Intelligence.Tests.Dependencies.DependencyReadEvidence;
using CE = Corfedo.Contracts.Dependencies.DependencyEcosystem;
using DependencyCoverageGap = Corfedo.Contracts.Dependencies.DependencyCoverageGap;
using DependencyFileKind = Corfedo.Data.Entities.Intelligence.DependencyFileKind;
using DependencyFileOutcome = Corfedo.Data.Entities.Intelligence.DependencyFileOutcome;
using DependencyReferenceKind = Corfedo.Data.Entities.Intelligence.DependencyReferenceKind;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies.Packages;

// The coverage a cross-repository dependency answer states: repositories analysed, the others by state, and the gaps the directory
// stores for the analysed ones, over every repository (the rollup path) or over the caller's own.
[Trait("Category", "Integration")]
public sealed class DependencyCoverageReadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Repository 0 has an npm manifest without a lockfile; repository 1 two of them and a malformed lockfile; repository 2 a Maven
    // pom.xml, which is no gap; repository 3's projection failed and repository 4's is pending.
    [Fact]
    public async Task Coverage_counts_states_and_sums_the_gaps_of_the_analysed_repositories()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var two = new EvidenceBuilder();
        two.Requirement(two.File("web/package.json", E.Npm, DependencyFileKind.Manifest, "package-json"), "lodash", "^4.17.0", DependencyReferenceKind.Range);
        two.Requirement(two.File("api/package.json", E.Npm, DependencyFileKind.Manifest, "package-json"), "lodash", "^4.17.0", DependencyReferenceKind.Range);
        two.File("broken/package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3", DependencyFileOutcome.Malformed);
        var maven = new EvidenceBuilder();
        maven.Requirement(maven.File("pom.xml", E.Maven, DependencyFileKind.Manifest, "maven-pom"), "org.example:lib", "1.0.0", DependencyReferenceKind.Version);
        var r = await h.ServeRepositoriesAsync(Manifest("lodash", "^4.17.0"), two.Output(), maven.Output(), Manifest("lodash", "^4.17.0"),
            Manifest("lodash", "^4.17.0"));
        await using (var db = h.SystemDb())
        {
            var failed = (await db.RepositoryPublications.IgnoreQueryFilters().SingleAsync(x => x.RepositoryId == r[3], Ct)).ServingBuildId!.Value;
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_versions SET "Outcome" = {(int)DependencyProjectionOutcome.Failed}, "Error" = 'invalid_artifact' WHERE "BuildId" = {failed}
                """, Ct);
        }
        await DropVersionAsync(h, r[4]);
        await h.DirectoryAsync();

        // Every repository: the directory reads the tenant's states and gaps.
        var all = await ReadAsync(h, new ListPackageDirectoryRequest());
        Assert.Equal(3, all.Coverage.Analysed);
        Assert.Equal([(DependencyCoverageState.Pending, 1L), (DependencyCoverageState.Failed, 1L)], all.Coverage.NotAnalysed.Select(x => (x.State, x.Repositories)));
        Assert.Equal([(CE.Npm, DependencyCoverageGap.FilesNotParsed, 1L, 1L), (CE.Npm, DependencyCoverageGap.ManifestsWithoutLockfile, 3L, 2L)], Gaps(all.Coverage));
        Assert.Empty(all.Coverage.TransitiveNotRecorded);

        // An ecosystem filter limits the gaps; Maven has no lockfile, so its transitive uses are never recorded.
        var mavenDirectory = await ReadAsync(h, new ListPackageDirectoryRequest { Ecosystem = CE.Maven });
        Assert.Equal((3L, 0), (mavenDirectory.Coverage.Analysed, mavenDirectory.Coverage.Gaps.Count));
        Assert.Equal([CE.Maven], mavenDirectory.Coverage.TransitiveNotRecorded);
        Assert.Equal([CE.Maven], (await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Maven, Name = "org.example:lib" })).Coverage.TransitiveNotRecorded);

        // The caller's own repositories: the scope's states and the gaps of its analysed repositories.
        var own = await ReadAsync(h, new ListPackageDirectoryRequest(), Only(h, r[0], r[3]));
        Assert.Equal(1, own.Coverage.Analysed);
        Assert.Equal([(DependencyCoverageState.Failed, 1L)], own.Coverage.NotAnalysed.Select(x => (x.State, x.Repositories)));
        Assert.Equal([(CE.Npm, DependencyCoverageGap.ManifestsWithoutLockfile, 1L, 1L)], Gaps(own.Coverage));

        var usage = await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Npm, Name = "lodash" }, Only(h, r[1], r[2], r[4]));
        Assert.Equal((2L, 1L, 1L), (usage.Coverage.Analysed, usage.UsingRepositories, usage.DeclaredOnlyRepositories));
        Assert.Equal([(DependencyCoverageState.Pending, 1L)], usage.Coverage.NotAnalysed.Select(x => (x.State, x.Repositories)));
        Assert.Equal([(CE.Npm, DependencyCoverageGap.FilesNotParsed, 1L, 1L), (CE.Npm, DependencyCoverageGap.ManifestsWithoutLockfile, 2L, 1L)], Gaps(usage.Coverage));

        var names = await ReadAsync(h, new CompletePackagesRequest { Prefix = "nothing-like-it", Limit = 5 }, Only(h, r[0], r[3]));
        Assert.Empty(names.Suggestions);
        Assert.Equal((1L, 1), (names.Coverage.Analysed, names.Coverage.NotAnalysed.Count));
    }

    // One repository's list states its build's gaps, Partial only for files not parsed, and the failure code of a failed projection.
    [Fact]
    public async Task Repository_list_states_its_gaps_and_the_failure()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var partial = new EvidenceBuilder();
        partial.Requirement(partial.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json"), "lodash", "^4.17.0", DependencyReferenceKind.Range);
        partial.File("broken/package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3", DependencyFileOutcome.Malformed);
        var r = await h.ServeRepositoriesAsync(partial.Output(), Manifest("lodash", "^4.17.0"), Manifest("lodash", "^4.17.0"));
        await using (var db = h.SystemDb())
        {
            var failed = (await db.RepositoryPublications.IgnoreQueryFilters().SingleAsync(x => x.RepositoryId == r[2], Ct)).ServingBuildId!.Value;
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_versions SET "Outcome" = {(int)DependencyProjectionOutcome.Failed}, "Error" = 'invalid_artifact' WHERE "BuildId" = {failed}
                """, Ct);
        }

        var first = await ReadAsync(h, new ListRepositoryDependenciesRequest { RepositoryId = r[0] });
        Assert.Equal((DependencyCoverageState.Partial, (string?)null), (first.State, first.Error));
        Assert.Equal([(CE.Npm, DependencyCoverageGap.FilesNotParsed, 1L, 1L), (CE.Npm, DependencyCoverageGap.ManifestsWithoutLockfile, 1L, 1L)],
            first.Gaps.Select(x => (x.Ecosystem, x.Kind, x.Files, x.Repositories)));

        var second = await ReadAsync(h, new ListRepositoryDependenciesRequest { RepositoryId = r[1] });
        Assert.Equal(DependencyCoverageState.Scanned, second.State);
        Assert.Equal([(CE.Npm, DependencyCoverageGap.ManifestsWithoutLockfile, 1L, 1L)], second.Gaps.Select(x => (x.Ecosystem, x.Kind, x.Files, x.Repositories)));

        var failure = await ReadAsync(h, new ListRepositoryDependenciesRequest { RepositoryId = r[2] });
        Assert.Equal((DependencyCoverageState.Failed, "invalid_artifact", 0, 0), (failure.State, failure.Error, failure.Gaps.Count, failure.Rows.Count));
    }

    private static (CE, DependencyCoverageGap, long, long)[] Gaps(DependencyCoverage coverage) =>
        [.. coverage.Gaps.Select(x => (x.Ecosystem, x.Kind, x.Files, x.Repositories))];
}
