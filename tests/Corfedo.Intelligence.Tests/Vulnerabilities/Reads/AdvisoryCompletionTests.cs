using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Intelligence.Tests.Vulnerabilities.VulnerabilityHarness;

namespace Corfedo.Intelligence.Tests.Vulnerabilities.Reads;

[Trait("Category", "Integration")]
public sealed class AdvisoryCompletionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // GHSA-many has 60 aliases CVE-2026-1000…1059; GHSA-two0 and GHSA-thre have one alias each. Only the many group
    // affects the repository.
    [Fact]
    public async Task Completion_returns_one_suggestion_per_group_with_its_alias_an_exact_token_first_and_workspace_markers()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-many-many-many", "vuln", "2.0.0", aliases: [.. Enumerable.Range(1000, 60).Select(i => $"CVE-2026-{i}")]),
            Advisory("GHSA-two0-two0-two0", "other", "1.0.0", aliases: ["CVE-2026-2000"]), Advisory("GHSA-thre-thre-thre", "third", "1.0.0", aliases: ["CVE-2026-3000"]));
        await h.ServeAsync(Npm("package-lock.json", ("vuln", "1.0.0")));
        await h.RunAsync();

        // The display ID is the group's CVE alias; a matched GHSA ID or another alias is returned beside it.
        var page = await CompleteAsync(h, new() { Prefix = "CVE-2026-", Limit = 3 });
        Assert.Equal([("CVE-2026-1000", (string?)null, SecurityAdvisoryMarker.Yes), ("CVE-2026-2000", null, SecurityAdvisoryMarker.No),
            ("CVE-2026-3000", null, SecurityAdvisoryMarker.No)], page.Suggestions.Select(x => (x.DisplayId, x.MatchedToken, x.Marker!.Value)));
        Assert.False(page.HasMore);
        Assert.True((await CompleteAsync(h, new() { Prefix = "CVE-2026-", Limit = 2 })).HasMore);
        Assert.NotNull(page.Suggestions[0].Title);

        var exact = await CompleteAsync(h, new() { Prefix = "ghsa-two0-two0-two0" });
        Assert.Equal(("CVE-2026-2000", "GHSA-two0-two0-two0"), (Assert.Single(exact.Suggestions).DisplayId, exact.Suggestions[0].MatchedToken!));
        Assert.Equal(("CVE-2026-1000", "CVE-2026-1059"), (Assert.Single((await CompleteAsync(h, new() { Prefix = "cve-2026-1059" })).Suggestions) is var alias
            ? (alias.DisplayId, alias.MatchedToken!) : default));

        // A serving build not yet evaluated makes every marker unknown; without a repository there is no marker.
        await h.ServeAsync(Npm("package-lock.json", ("vuln", "1.0.1")));
        var pending = await CompleteAsync(h, new() { Prefix = "GHSA-", Purpose = CompletionPurpose.SearchScope });
        Assert.All(pending.Suggestions, x => Assert.Equal(SecurityAdvisoryMarker.Unknown, x.Marker));
        Assert.Equal([(RepositorySecurityState.Pending, 1L)], pending.NotCurrent.Select(x => (x.State, x.Repositories)));
        var authority = h.Serving.Forge.Identity.Authority;
        var outside = await CompleteAsync(h, new() { Prefix = "GHSA-" }, authority with
        {
            Selection = authority.Selection with { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = [h.RepositoryId + 1_000] } }
        });
        Assert.Equal(3, outside.Suggestions.Count);
        Assert.All(outside.Suggestions, x => Assert.Null(x.Marker));
    }

    // Repository 0 installs vulnerable a and b, repository 1 b and c. No repository installs d.
    [Fact]
    public async Task Completion_without_a_prefix_lists_groups_affecting_current_repositories_most_affected_first()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-aaaa-aaaa-aaaa", "a", "2.0.0"), Advisory("GHSA-bbbb-bbbb-bbbb", "b", "2.0.0"),
            Advisory("GHSA-cccc-cccc-cccc", "c", "2.0.0"), Advisory("GHSA-dddd-dddd-dddd", "d", "2.0.0"));
        var r = await h.ServeRepositoriesAsync(Npm("package-lock.json", ("a", "1.0.0"), ("b", "1.0.0")), Npm("package-lock.json", ("b", "1.0.0"), ("c", "1.0.0")));
        await h.RunAsync();

        var all = await CompleteAsync(h, new() { Purpose = CompletionPurpose.SearchScope });
        Assert.Equal([("GHSA-bbbb-bbbb-bbbb", SecurityAdvisoryMarker.Yes), ("GHSA-aaaa-aaaa-aaaa", SecurityAdvisoryMarker.Yes),
            ("GHSA-cccc-cccc-cccc", SecurityAdvisoryMarker.Yes)], all.Suggestions.Select(x => (x.DisplayId, x.Marker!.Value)));
        Assert.All(all.Suggestions, x => Assert.Null(x.MatchedToken));
        Assert.False(all.HasMore);
        var first = await CompleteAsync(h, new() { Limit = 2 });
        Assert.Equal(["GHSA-bbbb-bbbb-bbbb", "GHSA-aaaa-aaaa-aaaa"], first.Suggestions.Select(x => x.DisplayId));
        Assert.True(first.HasMore);

        // Hidden repositories do not count; without a repository there is nothing to list.
        var authority = h.Serving.Forge.Identity.Authority;
        InvocationAuthority Only(params long[] ids) => authority with
        {
            Selection = authority.Selection with { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = ids } }
        };
        Assert.Equal(["GHSA-bbbb-bbbb-bbbb", "GHSA-cccc-cccc-cccc"], (await CompleteAsync(h, new(), Only(r[1]))).Suggestions.Select(x => x.DisplayId));
        Assert.Empty((await CompleteAsync(h, new(), Only(r[1] + 1_000))).Suggestions);

        // A repository whose evaluation is not current does not count.
        await h.ServeAsync(Npm("package-lock.json", ("a", "1.0.1")));
        var pending = await CompleteAsync(h, new());
        Assert.Equal(["GHSA-bbbb-bbbb-bbbb", "GHSA-cccc-cccc-cccc"], pending.Suggestions.Select(x => x.DisplayId));
        Assert.All(pending.Suggestions, x => Assert.Equal(SecurityAdvisoryMarker.Yes, x.Marker));
        Assert.Equal([(RepositorySecurityState.Pending, 1L)], pending.NotCurrent.Select(x => (x.State, x.Repositories)));

        // Findings of a merged group count for the group it was merged into.
        var into = await h.GroupOfAsync("GHSA-aaaa-aaaa-aaaa");
        await using (var db = h.SystemDb())
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.advisory_groups SET "State" = {(short)AdvisoryGroupState.Merged}, "MergedIntoGroupId" = {into}
                WHERE "DisplayId" = 'GHSA-cccc-cccc-cccc'
                """, Ct);
        Assert.Equal(["GHSA-aaaa-aaaa-aaaa", "GHSA-bbbb-bbbb-bbbb"], (await CompleteAsync(h, new())).Suggestions.Select(x => x.DisplayId));
    }

    private static async Task<CompleteSecurityAdvisoriesResponse> CompleteAsync(VulnerabilityHarness h, CompleteSecurityAdvisoriesRequest request,
        InvocationAuthority? authority = null) =>
        await h.Serving.Forge.Gateway(false).InvokeAsync(request, authority ?? h.Serving.Forge.Identity.Authority, Ct);
}
