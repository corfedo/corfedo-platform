using System.Text.Json.Nodes;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Intelligence.Tests.Advisories;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using static Corfedo.Intelligence.Tests.Dependencies.DependencyReadEvidence;

namespace Corfedo.Intelligence.Tests.Dependencies.Packages;

// The package directory read from the rollup: a caller with every repository and its findings reads the rollup, any other caller is
// counted over its own repositories by the walk over the rollup's order.
[Trait("Category", "Integration")]
public sealed class PackageDirectoryReadTests
{
    private static readonly string[] Pool = ["alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "vuln"];

    // Repository 0 uses vuln 1.0.0 and alpha, repository 1 alpha and bravo, repository 2 vuln 2.0.0; every vuln version has an open
    // finding.
    [Fact]
    public async Task A_restricted_caller_counts_only_its_repositories_and_the_findings_it_may_read()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await AdvisoryAsync(h);
        var r = await h.ServeRepositoriesAsync(VulnerabilityHarness.Npm("package-lock.json", ("vuln", "1.0.0"), ("alpha", "1.0.0")),
            VulnerabilityHarness.Npm("package-lock.json", ("alpha", "1.1.0"), ("bravo", "1.0.0")), VulnerabilityHarness.Npm("package-lock.json", ("vuln", "2.0.0")));
        await h.RunAsync();
        await h.DirectoryAsync();

        // Selecting every repository takes the counted path and gives the rollup's rows.
        var all = await ReadAsync(h, new ListPackageDirectoryRequest());
        var counted = await ReadAsync(h, new ListPackageDirectoryRequest(), Only(h, r));
        Assert.Equal(Rows(all), Rows(counted));
        Assert.Equal((3L, 3L), (counted.Total, counted.Coverage.Analysed));
        Assert.Equal([("vuln", 2L, 2L, (long?)2), ("alpha", 2, 2, 0), ("bravo", 1, 1, 0)],
            all.Rows.Select(x => (x.CanonicalName, x.Repositories, x.Versions, x.OpenFindings)));

        var first = await ReadAsync(h, new ListPackageDirectoryRequest(), Only(h, r[0], r[1]));
        Assert.Equal([("vuln", 1L, 1L, (long?)1), ("alpha", 2, 2, 0), ("bravo", 1, 1, 0)],
            first.Rows.Select(x => (x.CanonicalName, x.Repositories, x.Versions, x.OpenFindings)));
        Assert.Equal(["1.0.0"], first.Rows[0].Newest);
        Assert.Equal((3L, 2L), (first.Total, first.Coverage.Analysed));
        Assert.Equal([("alpha", 1L), ("bravo", 1)], (await ReadAsync(h, new ListPackageDirectoryRequest(), Only(h, r[1]))).Rows.Select(x => (x.CanonicalName, x.Repositories)));

        // Filters apply over the caller's own counts.
        Assert.Empty((await ReadAsync(h, new ListPackageDirectoryRequest { Findings = true }, Only(h, r[1]))).Rows);
        Assert.Equal(["vuln"], (await ReadAsync(h, new ListPackageDirectoryRequest { Findings = true }, Only(h, r[0]))).Rows.Select(x => x.CanonicalName));
        Assert.Equal(["alpha"], (await ReadAsync(h, new ListPackageDirectoryRequest { Query = "ALP" }, Only(h, r[0], r[1]))).Rows.Select(x => x.CanonicalName));
        Assert.Empty((await ReadAsync(h, new ListPackageDirectoryRequest { Ecosystem = DependencyEcosystem.Pypi }, Only(h, r[0]))).Rows);

        // Without SecurityRead the findings are neither shown nor ranked: vuln falls back to its repository count and name.
        var withoutSecurity = h.Serving.Forge.Identity.Authority with { Permissions = new() { Repository = RepositoryPermissions.ActiveAll
            & ~(RepositoryPermissions.SecurityRead | RepositoryPermissions.SecurityWrite) } };
        var hidden = await ReadAsync(h, new ListPackageDirectoryRequest(), withoutSecurity);
        Assert.Equal([("alpha", 2L, (long?)null), ("vuln", 2, null), ("bravo", 1, null)], hidden.Rows.Select(x => (x.CanonicalName, x.Repositories, x.OpenFindings)));
        Assert.All(hidden.Rows, x => Assert.Null(x.Severity));
        Assert.Empty((await ReadAsync(h, new ListPackageDirectoryRequest { Findings = true }, withoutSecurity)).Rows);

        // A cursor continues only its filters and the path it was taken on.
        var page = await ReadAsync(h, new ListPackageDirectoryRequest { Limit = 1 }, Only(h, r[0], r[1]));
        Assert.Equal(["alpha"], (await ReadAsync(h, new ListPackageDirectoryRequest { Limit = 1, Cursor = page.NextCursor }, Only(h, r[0], r[1])))
            .Rows.Select(x => x.CanonicalName));
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => ReadAsync(h,
            new ListPackageDirectoryRequest { Limit = 1, Cursor = page.NextCursor, Query = "a" }, Only(h, r[0], r[1])))).Code);
        var whole = await ReadAsync(h, new ListPackageDirectoryRequest { Limit = 1 });
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => ReadAsync(h,
            new ListPackageDirectoryRequest { Limit = 1, Cursor = whole.NextCursor }, Only(h, r[0], r[1])))).Code);
    }

    // The walk stops once no later package can enter the page; its pages, read to the end, equal a full sort of every package by
    // the caller's own counts, for random repositories, caller sets and page sizes. The vulnerable package ranks first wherever
    // the caller sees it.
    [Fact]
    public async Task Restricted_pages_equal_a_full_sort_by_the_callers_own_counts()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await AdvisoryAsync(h);
        var random = new Random(7);
        var uses = Enumerable.Range(0, 8).Select(_ => Pool.Where(_ => random.Next(3) > 0).DefaultIfEmpty("alpha").ToArray()).ToArray();
        var r = await h.ServeRepositoriesAsync([.. uses.Select(x => VulnerabilityHarness.Npm("package-lock.json", [.. x.Select(n => (n, "1.0.0"))]))]);
        await h.RunAsync();
        await h.DirectoryAsync();

        for (var round = 0; round < 12; round++)
        {
            var chosen = Enumerable.Range(0, r.Length).Where(_ => random.Next(2) == 0).DefaultIfEmpty(round % r.Length).ToArray();
            var limit = random.Next(1, 4);
            (string, long)[] expected = [.. Pool.Select(n => (Name: n, Count: chosen.LongCount(i => uses[i].Contains(n)))).Where(x => x.Count > 0)
                .OrderByDescending(x => x.Name == "vuln").ThenByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.Ordinal)];
            var rows = new List<PackageDirectoryRow>();
            var totals = new HashSet<long>();
            string? cursor = null;
            do
            {
                var page = await ReadAsync(h, new ListPackageDirectoryRequest { Limit = limit, Cursor = cursor }, Only(h, [.. chosen.Select(i => r[i])]));
                rows.AddRange(page.Rows);
                totals.Add(page.Total);
                cursor = page.NextCursor;
            } while (cursor is not null);
            Assert.Equal(expected, rows.Select(x => (x.CanonicalName, x.Repositories)));
            Assert.Equal([expected.LongLength], totals);
        }
    }

    private static Task AdvisoryAsync(VulnerabilityHarness h) => h.AdvisoriesAsync("vuln", OsvFixtures.Record("GHSA-vuln-vuln-vuln", "2026-02-01T00:00:00Z",
        affected: new JsonArray(new JsonObject
        {
            ["package"] = new JsonObject { ["ecosystem"] = "npm", ["name"] = "vuln" },
            ["ranges"] = new JsonArray(new JsonObject { ["type"] = "SEMVER", ["events"] = new JsonArray(new JsonObject { ["introduced"] = "0" }) })
        })));

    private static string[] Rows(ListPackageDirectoryResponse response) => [.. response.Rows.Select(x => string.Join('|', x.Ecosystem, x.CanonicalName, x.Name,
        x.Repositories, x.Versions, string.Join(',', x.Newest), x.OpenFindings, x.UncertainFindings, x.Severity))];
}
