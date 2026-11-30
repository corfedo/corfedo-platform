using Corfedo.Data.Entities.Catalog;
using System.Text.Json;
using Corfedo.Testing.Hosting.EndToEnd;
using Corfedo.Testing.Processes;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Sources.Forge;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Indexing.EndToEnd;

[Trait("Category", "EndToEnd")]
public sealed class IndexerIndexingTests
{
    [Fact(Explicit = true)]
    public async Task Published_worker_indexes_the_pinned_repository_and_accepts_one_atomic_build()
    {
        var inputs = EngineTestInputs.Read();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, origin: "https://github.com");
        forge.Commit = EngineIndexerFixture.RepositoryCommit;
        forge.BuildRepository = new GitHubRepository { ExternalRepositoryId = 7528679, GlobalId = "R_7528679", FullName = "octokit/octokit.net",
            CloneUrl = "https://github.com/octokit/octokit.net.git", Archived = false, Disabled = false, Fork = false, Visibility = RepositoryVisibility.Private };
        forge.Pages[1] = new GitHubRepositoryPage { Repositories = [forge.BuildRepository], HasMore = false };
        var request = await forge.CreateBuildRequestAsync();
        var configuration = (await forge.Gateway(false).InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = request.RepositoryId,
            ExpectedRevision = 1, RefSelector = "refs/heads/main", Settings = new RepositoryIndexSettings { MaxFileBytes = 512 * 1024,
                MaxPartitionBytes = 8 * 1024 * 1024, ExcludeOverrides = ["**/bin/**", "**/obj/**"] } }, forge.Identity.Authority, cancellationToken)).Configuration;
        var build = (await forge.Gateway(false).InvokeAsync(request with { ExpectedConfigurationRevision = configuration.Revision }, forge.Identity.Authority, cancellationToken)).Build;
        Assert.Equal(EngineIndexerFixture.RepositoryCommit, build.PinnedCommit);
        await using var engine = await EngineIndexerFixture.CreateAsync(inputs, forge);
        await engine.StartWorkerAsync();
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb(); var current = await db.IndexBuilds.SingleAsync(cancellationToken);
            return current.State is IndexBuildState.Accepted or IndexBuildState.Failed;
        }, "published worker acceptance for octokit/octokit.net", TimeSpan.FromMinutes(4));
        await using (var db = forge.Identity.TenantDb())
        {
            var accepted = await db.IndexBuilds.SingleAsync(cancellationToken); var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken);
            var artifacts = await db.IndexArtifacts.ToArrayAsync(cancellationToken);
            Assert.Equal(IndexBuildState.Accepted, accepted.State);
            Assert.Equal(EngineIndexerFixture.RepositoryCommit, accepted.PinnedCommit); Assert.Equal(1, accepted.CurrentAttemptNumber);
            Assert.Equal(IndexAttemptState.Accepted, attempt.State); Assert.NotNull(attempt.CompletionId);
            Assert.True(artifacts.Count(x => x.Kind == IndexArtifactKind.Shard) > 1, "The real repository must produce multiple shards.");
            Assert.Contains(artifacts, x => x.Kind == IndexArtifactKind.Dependencies);
            Assert.Equal(build.BuildId, (await db.RepositoryPublications.SingleAsync(cancellationToken)).TargetBuildId);
            Assert.Equal(build.BuildId, (await db.DependencyProjections.SingleAsync(cancellationToken)).DesiredBuildId);
            Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken));
            foreach (var artifact in artifacts)
            {
                var bytes = await File.ReadAllBytesAsync(Path.Combine(engine.Control.Artifacts.Root, artifact.StorageKey), cancellationToken);
                Assert.Equal(artifact.ContentHash, System.Security.Cryptography.SHA256.HashData(bytes));
                Assert.Equal(artifact.SizeBytes, bytes.LongLength);
            }
            await Eventual.UntilAsync(async () => await Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(db,
                Corfedo.Features.Fleet.Reconciliation.FleetSubscriptions.BuildAccepted, cancellationToken) == 1, "accepted-build event job");
            await File.WriteAllTextAsync(Path.Combine(engine.Workspace, "accepted.json"), JsonSerializer.Serialize(new {
                repository = "octokit/octokit.net", commit = EngineIndexerFixture.RepositoryCommit,
                shards = artifacts.Count(x => x.Kind == IndexArtifactKind.Shard), artifacts = artifacts.Length,
                bytes = artifacts.Sum(x => x.SizeBytes), attempt = accepted.CurrentAttemptNumber }), cancellationToken);
        }
        Assert.Equal(0, await engine.StopWorkerAsync());
    }
}
