using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Intelligence.Tests.Vulnerabilities.VulnerabilityHarness;

namespace Corfedo.Intelligence.Tests.Vulnerabilities.Reads;

[Trait("Category", "Integration")]
public sealed class AdvisoryQualifierTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // An open finding of the advisory, named by its ID or an alias, decides affected_by: and its negation; an unknown advisory affects
    // nothing. An uncertain finding leaves the repository undecided, and so does an evaluation of another build than search reads.
    [Fact]
    public async Task Affected_by_selects_repositories_by_open_findings_of_the_searched_build()
    {
        await using var h = await CreateAsync();
        await h.AdvisoriesAsync("npm", Advisory("GHSA-aaaa-aaaa-aaaa", "lodash", "4.17.21", aliases: ["CVE-2026-0001"]));
        await h.ServeAsync(Npm("package-lock.json", ("lodash", "4.17.19")));
        await h.RunAsync();
        Assert.Equal((1, 0), await SelectAsync(h, "affected_by:GHSA-aaaa-aaaa-aaaa"));
        Assert.Equal((1, 0), await SelectAsync(h, "affected_by:CVE-2026-0001"));
        Assert.Equal((0, 0), await SelectAsync(h, "affected_by:GHSA-zzzz-zzzz-zzzz"));
        Assert.Equal((0, 0), await SelectAsync(h, "-affected_by:GHSA-aaaa-aaaa-aaaa"));
        Assert.Equal((1, 0), await SelectAsync(h, "-affected_by:GHSA-zzzz-zzzz-zzzz"));
        // A search over a selected repository binds the qualifier into its continuation intent and reports the whole scope.
        await h.Serving.Forge.WaitForReadStateAsync();
        var page = (await h.Serving.Forge.Search(false).InvokeAsync(new SearchCodeRequest { Query = "affected_by:GHSA-aaaa-aaaa-aaaa needle" },
            h.Serving.Forge.Identity.Authority, Ct)).Page;
        Assert.Equal(1, page.Scope!.IncludedCount);

        await using (var db = h.SystemDb())
            await db.VulnerabilityFindings.IgnoreQueryFilters().ExecuteUpdateAsync(u => u.SetProperty(x => x.Detection, VulnerabilityDetection.Uncertain)
                .SetProperty(x => x.UncertainReason, VulnerabilityUncertainReason.InstalledVersionInvalid), Ct);
        var uncertain = await PrepareAsync(h, "affected_by:GHSA-aaaa-aaaa-aaaa");
        Assert.Empty(uncertain.Repositories);
        var exclusion = Assert.Single(uncertain.Selection!.Summary().Exclusions);
        Assert.Equal(("affected_by", "GHSA-aaaa-aaaa-aaaa", false, ScopeExclusionReason.Uncertain, 1),
            (exclusion.Qualifier, exclusion.Value, exclusion.Negated, exclusion.Reason, exclusion.Repositories));

        await using (var db = h.SystemDb())
            await db.VulnerabilityProjections.IgnoreQueryFilters().ExecuteUpdateAsync(u => u.SetProperty(x => x.EvaluatedBuildId, Guid.CreateVersion7()), Ct);
        var pending = await PrepareAsync(h, "-affected_by:GHSA-zzzz-zzzz-zzzz");
        Assert.Empty(pending.Repositories);
        exclusion = Assert.Single(pending.Selection!.Exclusions);
        Assert.Equal((true, ScopeExclusionReason.NotAnalysed), (exclusion.Negated, exclusion.Reason));
    }

    private static async Task<(int Included, int Exclusions)> SelectAsync(VulnerabilityHarness h, string query)
    {
        var read = await PrepareAsync(h, query);
        return (read.Repositories.Count, read.Selection!.Exclusions.Sum(x => x.Repositories));
    }

    private static async Task<PreparedCodeRead> PrepareAsync(VulnerabilityHarness h, string query)
    {
        await h.Serving.Forge.WaitForReadStateAsync();
        return await h.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { Qualifiers = CodeQueryParser.Parse(query).Scope });
    }
}
