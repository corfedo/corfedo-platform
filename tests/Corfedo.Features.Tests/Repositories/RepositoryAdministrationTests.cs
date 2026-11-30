using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Repositories;

[Trait("Category", "Integration")]
public sealed class RepositoryAdministrationTests
{
    private static Task<EngineControlFixture> ControlAsync(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: forge.ObservedConnectionString);
    private static Task<CompleteBuildResponse> CompleteAsync(EngineControlFixture control, CompleteBuildRequest input) =>
        new BuildCoordinator.BuildCoordinatorClient(control.Channel).CompleteBuildAsync(input, control.Headers()).ResponseAsync;

    // Builds list newest first; an accepted build reports when it ran and its artifact size.
    [Fact]
    public async Task Build_history_lists_builds_newest_first_with_origin_timing_and_artifact_size()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var ct = TestContext.Current.CancellationToken;
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(ct);
        var repositoryId = (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority, ct)).Repositories.Single().RepositoryId;
        var configuration = (await forge.Gateway(false).InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = repositoryId }, forge.Identity.Authority, ct)).Configuration;
        forge.Commit = new('b', 40);
        var next = (await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repositoryId,
            ExpectedConfigurationRevision = configuration.Revision, IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, ct)).Build;
        var page = await forge.Gateway(true).InvokeAsync(new ListIndexBuildsRequest { RepositoryId = repositoryId, Limit = 1 }, forge.Identity.Authority, ct);
        var pending = Assert.Single(page.Builds);
        Assert.Equal(next.BuildId, pending.BuildId); Assert.Equal(BuildStatus.Pending, pending.Status); Assert.Equal(BuildOrigin.Manual, pending.Origin);
        Assert.Equal(forge.Identity.Actor, pending.RequestedBy); Assert.Equal("HEAD", pending.RefSelector);
        Assert.Equal(new string('b', 40), pending.PinnedCommit); Assert.Null(pending.StartedAt); Assert.Null(pending.FinishedAt); Assert.Null(pending.ArtifactBytes);
        Assert.NotNull(page.NextCursor);
        var rest = await forge.Gateway(true).InvokeAsync(new ListIndexBuildsRequest { RepositoryId = repositoryId, Cursor = page.NextCursor }, forge.Identity.Authority, ct);
        var accepted = Assert.Single(rest.Builds); Assert.Null(rest.NextCursor);
        Assert.Equal(BuildStatus.Accepted, accepted.Status); Assert.Equal(1, accepted.Attempts); Assert.Null(accepted.Failure); Assert.Empty(accepted.Diagnostics);
        Assert.NotNull(accepted.StartedAt); Assert.True(accepted.ArtifactBytes > 0);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await forge.Gateway(false).InvokeAsync(
            new ListIndexBuildsRequest { RepositoryId = repositoryId, Cursor = "x" }, forge.Identity.Authority, ct))).Code);
    }

    // A failed build names its reason and, for callers with the repository's administration read, the indexer's diagnostics.
    [Fact]
    public async Task Failed_build_lists_its_reason_and_the_indexer_diagnostics()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var ct = TestContext.Current.CancellationToken;
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        input.Failure = new() { Kind = BuildFailureKind.Extraction, Diagnostics = { new Diagnostic { Code = "parse", Message = "Unreadable file", Path = "src/a.c" } } };
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(ct);
        // A build fails at its attempt limit; the test sets that state instead of repeating attempts.
        await using (var db = forge.Identity.TenantDb())
            await db.Database.ExecuteSqlRawAsync("UPDATE indexing.builds SET \"State\" = 3", ct);
        var repositoryId = (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority, ct)).Repositories.Single().RepositoryId;
        var failed = Assert.Single((await forge.Gateway(true).InvokeAsync(new ListIndexBuildsRequest { RepositoryId = repositoryId }, forge.Identity.Authority, ct)).Builds);
        Assert.Equal(BuildStatus.Failed, failed.Status); Assert.Equal(BuildFailureReason.Extraction, failed.Failure); Assert.NotNull(failed.FinishedAt);
        var diagnostic = Assert.Single(failed.Diagnostics); Assert.Equal(("parse", "Unreadable file", "src/a.c"), (diagnostic.Code, diagnostic.Message, diagnostic.Path));
    }

    // Turning indexing off refuses Index now and is audited; a stale revision conflicts; turning it on admits builds again.
    [Fact]
    public async Task Indexing_toggle_pauses_builds_checks_the_revision_and_is_audited()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await fixture.CreateBuildRequestAsync();
        var gateway = fixture.Gateway(false); var ct = TestContext.Current.CancellationToken;
        var repository = await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = request.RepositoryId }, fixture.Identity.Authority, ct);
        Assert.True(repository.IndexingEnabled);
        var off = await gateway.InvokeAsync(new SetRepositoryIndexingRequest { RepositoryId = request.RepositoryId, ExpectedRevision = repository.Revision, Enabled = false },
            fixture.Identity.Authority, ct);
        Assert.False(off.IndexingEnabled); Assert.Equal(repository.Revision + 1, off.Revision);
        var read = await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = request.RepositoryId }, fixture.Identity.Authority, ct);
        Assert.False(read.IndexingEnabled); Assert.Equal(RepositoryStatus.NotIndexed, read.Status);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, fixture.Identity.Authority, ct))).Code);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            new SetRepositoryIndexingRequest { RepositoryId = request.RepositoryId, ExpectedRevision = repository.Revision, Enabled = true }, fixture.Identity.Authority, ct))).Code);
        var on = await gateway.InvokeAsync(new SetRepositoryIndexingRequest { RepositoryId = request.RepositoryId, ExpectedRevision = off.Revision, Enabled = true },
            fixture.Identity.Authority, ct);
        Assert.True(on.IndexingEnabled); Assert.Equal(off.Revision + 1, on.Revision);
        Assert.Equal(BuildStatus.Pending, (await gateway.InvokeAsync(request, fixture.Identity.Authority, ct)).Build.Status);
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal(["repository.indexing.disabled", "repository.indexing.enabled"], await db.AuditEvents
            .Where(x => x.Action.StartsWith("repository.indexing.")).OrderBy(x => x.CreatedAt).Select(x => x.Action).ToArrayAsync(ct));
    }

    [Fact]
    public async Task Repository_connections_name_the_connection_builds_use()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await fixture.CreateBuildRequestAsync();
        var ct = TestContext.Current.CancellationToken;
        var connections = await fixture.Gateway(true).InvokeAsync(new ListRepositoryConnectionsRequest { RepositoryId = request.RepositoryId }, fixture.Identity.Authority, ct);
        var connection = Assert.Single(connections.Connections);
        Assert.Equal("Forge", connection.Name); Assert.Equal(SourceProvider.GitHub, connection.Provider); Assert.True(connection.Enabled); Assert.True(connection.UsedForBuilds);
    }
}
