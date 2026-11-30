using Corfedo.Data.Entities.Catalog;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Sources.Forge;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Corfedo.Testing.Hosting.EndToEnd;

public static class EngineAdditionalRepositories
{
    private static readonly (long Id, string Name, string Commit)[] Additional =
    [
        (417862, "octokit/octokit.rb", "6d02a4b506aaf6a6b6b1a04e065dd23c697275ce"),
        (711976, "octokit/octokit.js", "bc34deaf357486594c41f167c05921d16e6aabe9")
    ];
    public static async Task<long[]> AcceptAsync(ForgeTestFixture forge)
    {
        var metadata = Additional.Select(x => new GitHubRepository { ExternalRepositoryId = x.Id, GlobalId = "R_" + x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), FullName = x.Name,
            CloneUrl = "https://github.com/" + x.Name + ".git", Archived = false, Disabled = false, Fork = false, Visibility = RepositoryVisibility.Public }).ToArray();
        foreach (var item in metadata) forge.BuildRepositories[item.ExternalRepositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = item;
        forge.Pages[1] = new() { Repositories = [forge.BuildRepository, .. metadata], HasMore = false };
        var rule = Assert.Single((await forge.Gateway(false).InvokeAsync(new ListDiscoveryRulesRequest(), forge.Identity.Authority)).Rules);
        await forge.DiscoverAsync(rule);
        // The listing shows discovered repositories once the change feed delivers them.
        IReadOnlyList<RepositoryListing> repositories = [];
        await Eventual.UntilAsync(async () =>
        {
            repositories = (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority)).Repositories;
            return Additional.All(item => repositories.Any(x => x.Name == "github.com/" + item.Name));
        }, "discovered repositories listed", TimeSpan.FromSeconds(30));
        var ids = new List<long>();
        foreach (var item in Additional)
        {
            var repository = Assert.Single(repositories, x => x.Name == "github.com/" + item.Name);
            forge.Commit = item.Commit;
            var configuration = (await forge.Gateway(false).InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = repository.RepositoryId,
                ExpectedRevision = 1, RefSelector = "refs/heads/main", Settings = new() { MaxFileBytes = 512 * 1024,
                    MaxPartitionBytes = 8 * 1024 * 1024, ExcludeOverrides = ["**/node_modules/**", "**/vendor/**"] } }, forge.Identity.Authority)).Configuration;
            var build = (await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repository.RepositoryId,
                ExpectedConfigurationRevision = configuration.Revision, IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority)).Build;
            Assert.Equal(item.Commit, build.PinnedCommit); ids.Add(repository.RepositoryId);
            await Eventual.UntilAsync(async () =>
            {
                await using var db = forge.Identity.TenantDb(); var current = await db.IndexBuilds.SingleAsync(x => x.BuildId == build.BuildId);
                Assert.NotEqual(IndexBuildState.Failed, current.State);
                return current.State == IndexBuildState.Accepted;
            }, "additional pinned public repository accepted", TimeSpan.FromMinutes(4));
        }
        return ids.ToArray();
    }

}
