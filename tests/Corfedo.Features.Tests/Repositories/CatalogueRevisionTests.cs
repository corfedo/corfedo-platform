using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Tests.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Repositories;

[Collection("Indexing admission")]
[Trait("Category", "Integration")]
public sealed class CatalogueRevisionTests
{
    // Worker discovery must advance catalogue authority for additions and renames, while unchanged rediscovery retains the same
    // authority and canonical repository identity.
    [Fact]
    public async Task Discovery_addition_rename_and_unchanged_rediscovery_have_coherent_revisions()
    {
        await using var f = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = f.Gateway(false);
        var rule = await f.CreateRuleAsync(false);
        async Task<long> Revision()
        {
            await using var db = f.Identity.TenantDb(); return await db.TenantCatalogueStates.Select(x => x.Revision).SingleAsync();
        }
        await f.DiscoverAsync(rule, false);
        var revision = await Revision(); Assert.True(revision > 0);
        var repository = Assert.Single((await gateway.InvokeAsync(new ListRepositoriesRequest(), f.Identity.Authority, TestContext.Current.CancellationToken)).Repositories);
        await f.DiscoverAsync(rule, false); Assert.Equal(revision, await Revision());
        f.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42, "corfedo/renamed")], HasMore = false };
        await f.DiscoverAsync(rule, false); Assert.Equal(revision + 1, await Revision());
        // The listing reads the Gateway's in-memory catalogue, which follows the change feed.
        await f.WaitForFeedAsync();
        var renamed = Assert.Single((await gateway.InvokeAsync(new ListRepositoriesRequest(), f.Identity.Authority, TestContext.Current.CancellationToken)).Repositories);
        Assert.Equal(repository.RepositoryId, renamed.RepositoryId); Assert.Equal("forge.example/corfedo/renamed", renamed.Name);
    }

    // Both ref-resolution and worker clone-access refresh can rename a repository. Their owning commits must advance
    // catalogue authority exactly once and preserve the canonical repository and captured build identity.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Build_request_and_clone_minting_refresh_advance_name_authority(bool claim)
    {
        await using var f = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var request = await f.CreateBuildRequestAsync();
        if (claim) await f.Gateway(false).InvokeAsync(request, f.Identity.Authority, TestContext.Current.CancellationToken);
        f.BuildRepository = ForgeTestFixture.Repository(42, "corfedo/refreshed");
        if (claim)
        {
            await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: f.Identity, configure: f.ConfigureControl, files: f.ControlFiles);
            var worker = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(worker, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
            var result = await new BuildCoordinator.BuildCoordinatorClient(control.Channel).ClaimBuildsAsync(new() { Node = worker.Node, AvailableSlots = 1 }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal((ulong)request.RepositoryId, Assert.Single(result.Assignments).Content.RepositoryId);
        }
        else await f.Gateway(true).InvokeAsync(request, f.Identity.Authority, TestContext.Current.CancellationToken);
        await using var db = f.Identity.TenantDb();
        Assert.Equal(2, await db.TenantCatalogueStates.Select(x => x.Revision).SingleAsync(cancellationToken: TestContext.Current.CancellationToken));
        var repository = await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(request.RepositoryId, repository.RepositoryId);
        Assert.Equal("corfedo/refreshed", repository.CurrentName);
        Assert.Equal(repository.RepositoryId, (await db.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RepositoryId);
        Assert.All(f.Observation.ConnectionsDuringProviderCall, connections => Assert.Equal(0, connections));
    }

    // A clone-metadata rename may wait for catalogue authority. Expiry during that wait must refuse assignment,
    // roll back the rename/revision, and recover the unused capacity reservation without granting upload authority.
    [Fact]
    public async Task Catalogue_lock_wait_cannot_grant_an_expired_assignment()
    {
        await using var f = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await f.CreateBuildRequestAsync();
        var build = (await f.Gateway(false).InvokeAsync(request, f.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        f.BuildRepository = ForgeTestFixture.Repository(42, "corfedo/renamed");
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: f.Identity, configure: f.ConfigureControl, files: f.ControlFiles);
        var worker = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(worker, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        DateTimeOffset expiry = default;
        f.DuringProviderCall = async () =>
        {
            f.DuringProviderCall = null;
            // The reservation's lease, shortened to expire 2 seconds after the read.
            var reserved = await BuildLeaseRecords.ReadAsync(control, build.BuildId);
            await BuildLeaseRecords.AgeAsync(control, build.BuildId, reserved.ExpiresAt!.Value - reserved.ReadAt - TimeSpan.FromSeconds(2));
            expiry = reserved.ReadAt + TimeSpan.FromSeconds(2);
        };
        await using var blocker = f.Identity.TenantDb(); await using var transaction = await blocker.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM catalog.tenant_catalogue WHERE \"TenantId\" = {f.Identity.Tenant} FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var claiming = new BuildCoordinator.BuildCoordinatorClient(control.Channel).ClaimBuildsAsync(
            new() { Node = worker.Node, AvailableSlots = 1 }, control.Headers(), cancellationToken: timeout.Token).ResponseAsync;
        try
        {
            await Eventual.UntilAsync(async () =>
            {
                await using var db = f.Identity.SystemDb();
                return await db.Database.SqlQueryRaw<bool>("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock') AS \"Value\"").SingleAsync(timeout.Token);
            }, "assignment waiting on catalogue authority", TimeSpan.FromSeconds(5));
            await Eventual.UntilAsync(async () =>
            {
                await using var db = f.Identity.SystemDb();
                return expiry != default && await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(timeout.Token) > expiry;
            }, "database reservation expiry", TimeSpan.FromSeconds(5));
        }
        finally { await transaction.RollbackAsync(TestContext.Current.CancellationToken); }
        Assert.Empty((await claiming).Assignments);
        await using var check = f.Identity.TenantDb();
        Assert.Equal(1, await check.TenantCatalogueStates.Select(x => x.Revision).SingleAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("corfedo/repo42", await check.Repositories.Select(x => x.CurrentName).SingleAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null((await check.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).AssignedAt);
        Assert.Equal(0, (await check.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
    }

    // Discovery failure after SQL saves must roll back catalogue authority with generated repositories, page progress and audit.
    [Fact]
    public async Task Failed_discovery_commit_cannot_leave_a_catalogue_revision()
    {
        var fault = new RollbackAfterSave(async (db, ct) =>
        {
            Assert.Equal(1, await db.TenantCatalogueStates.Select(x => x.Revision).SingleAsync(ct));
        }, db => db.AuditEvents.Local.Any(x => x.Action == "discovery.page.accepted"));
        await using var f = await ForgeTestFixture.CreateAsync(TestOperations.Register, fault); var rule = await f.CreateRuleAsync();
        await f.Gateway(false).InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = rule.ForgeConnectionId, Kind = SourceSyncKind.Discovery },
            f.Identity.Authority, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InjectedCommitFailure>(() => f.RunSyncSliceAsync(rule.ForgeConnectionId));
        Assert.True(fault.Observed);
        await using var check = f.Identity.TenantDb(); Assert.Empty(await check.TenantCatalogueStates.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await check.Repositories.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Equal(1, (await check.DiscoveryRuns.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).NextPage);
        Assert.Empty(await check.AuditEvents.Where(x => x.Action == "discovery.page.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
}
