using Corfedo.Features.Fleet.Publication;
using Corfedo.Testing.Postgres;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Identity.ClientConnections;
using Corfedo.Features.Fleet.Reconciliation;
using Microsoft.EntityFrameworkCore;
using Corfedo.Testing.Audit;
using Corfedo.Contracts.Repositories;
using Corfedo.Testing.Hosting.Events;
using Corfedo.Testing.Application.Execution;
using Corfedo.Features.Indexing.Revocation;

namespace Corfedo.Features.Tests.Repositories.Catalogue;

[Trait("Category", "Integration")]
public sealed class RepositoryDeletionTests
{
    // Local and mTLS deletion must atomically fence catalogue authority, which removes the repository from access without advancing the
    // tenant access revision and blocks publication before any subscriber runs. The Fleet and Indexing subscribers of the deletion event
    // then clear the publication, advance routing and unload offline placements;
    // late READY, publication and deletion retries must not resurrect the repository or advance catalogue authority again.
    [Fact]
    public async Task Canonical_fence_blocks_late_publication_and_removes_offline_placements()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node); await f.ReportAsync(ServingFixture.Ready(snapshot));
        var selected = await ClientConnectionSeed.ConnectionAsync(f.Forge.Identity, f.Forge.Identity.Actor, repositories: [build.RepositoryId]);
        var run = Assert.IsType<FleetRepositoryRun>(await f.ClaimAsync(build));
        long revision, access, routing, catalogue;
        await using (var db = f.Forge.Identity.TenantDb())
        {
            revision = (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision;
            access = (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision; routing = (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision;
            catalogue = (await db.TenantCatalogueStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision;
        }
        // The fixture's build requested Fleet's work before the deletion.
        Assert.Single(await EventJobs.TakeAsync(f.Forge, FleetSubscriptions.BuildRequested, 1));
        var result = await f.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = build.RepositoryId, ExpectedRevision = revision }, f.Forge.Identity.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(revision + 1, result.FenceRevision); Assert.Equal(access, result.AccessRevision);
        // Deletion leaves client connection selections to the identity subscriber of its event. The Gateway runs that subscriber once its
        // durable listeners are assigned, so the selection and the queued event are checked right after the deletion.
        await using (var db = f.Forge.Identity.TenantDb())
            Assert.Equal([build.RepositoryId], await db.ClientConnectionRepositories.Where(x => x.ClientConnectionId == selected.ConnectionId).Select(x => x.RepositoryId).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(result.FenceRevision, Assert.Single(await EventJobs.TakeAsync(f.Forge, IdentitySubscriptions.DeletionRequested, 1)).FenceRevision);
        Assert.False(await f.Control.Destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = run }, TestContext.Current.CancellationToken));
        await f.CompleteAsync(run);
        Assert.Single(await EventJobs.TakeAsync(f.Forge, FleetSubscriptions.DeletionRequested, 1));
        Assert.Single(await EventJobs.TakeAsync(f.Forge, IndexingSubscriptions.DeletionRequested, 1));
        await RepositoryDeletionEvents.DeliverAsync(f.Control.Destination, f.Tenant, build.RepositoryId, result.FenceRevision, TestContext.Current.CancellationToken);
        await using (var db = f.Forge.Identity.TenantDb())
            Assert.Equal(routing + 1, (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        // Node absence does not prevent the canonical fence or the durable unload instruction.
        Assert.True(await f.ReconcileAsync(build)); Assert.Empty((await f.SnapshotAsync(node)).Search);
        await f.ReportAsync(ServingFixture.Ready(snapshot)); Assert.False(await f.PublishAsync(build));
        var retry = await Assert.ThrowsAsync<OperationFailure>(async () => await f.Forge.Gateway(false)
            .InvokeAsync(new DeleteRepositoryRequest { RepositoryId = build.RepositoryId, ExpectedRevision = revision }, f.Forge.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, retry.Code);
        await using var check = f.Forge.Identity.TenantDb();
        Assert.Equal(catalogue + 1, (await check.TenantCatalogueStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        Assert.Equal(RepositoryLifecycle.Deleting, (await check.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Lifecycle);
        Assert.Null((await check.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
        var cleanup = await check.RepositoryCleanupIntents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.True(cleanup.ArtifactCleanupPending); Assert.True(cleanup.ProjectionCleanupPending);
        Assert.Equal(result.FenceRevision, cleanup.FenceRevision); Assert.Empty(await check.DesiredPlacements.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await check.AuditEvents.Where(x => x.Action == "catalog.repository.deleted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // An after-save fault must roll back lifecycle, access/catalogue revisions, cleanup intent, audit and event jobs together.
    [Fact]
    public async Task Deletion_eligibility_revisions_cleanup_audit_and_events_roll_back_together()
    {
        var fault = new RollbackAfterSave(async (db, ct) =>
        {
            Assert.Equal(RepositoryLifecycle.Deleting, (await db.Repositories.SingleAsync(ct)).Lifecycle);
            Assert.Equal(2, (await db.TenantCatalogueStates.SingleAsync(ct)).Revision);
            Assert.Single(await db.RepositoryCleanupIntents.ToArrayAsync(ct));
            Assert.Equal(1, await EventJobs.PublishedAsync(db, FleetSubscriptions.DeletionRequested, ct));
        }, db => db.AuditEvents.Local.Any(x => x.Action == "catalog.repository.deleted"));
        await using var f = await ForgeTestFixture.CreateAsync(TestOperations.Register, fault); var build = await f.CreateBuildRequestAsync();
        long revision, access;
        await using (var db = f.Identity.TenantDb())
        { revision = (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision; access = (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision; }
        await InvocationFailures.InternalAsync<InjectedCommitFailure>(async () => await f.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = build.RepositoryId, ExpectedRevision = revision }, f.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.True(fault.Observed);
        await using var check = f.Identity.TenantDb();
        var repository = await check.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(RepositoryLifecycle.Active, repository.Lifecycle); Assert.Equal(revision, repository.Revision);
        Assert.Equal(access, (await check.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        Assert.Equal(1, (await check.TenantCatalogueStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        Assert.Empty(await check.RepositoryCleanupIntents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await check.AuditEvents.Where(x => x.Action == "catalog.repository.deleted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, await EventJobs.PublishedAsync(check, FleetSubscriptions.DeletionRequested, TestContext.Current.CancellationToken));
    }

    // Deleting a repository removes it from every saved context in the same transaction; each affected context advances its revision and
    // change time, and other contexts stay unchanged.
    [Fact]
    public async Task Deletion_removes_the_repository_from_saved_contexts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ForgeTestFixture.CreateAsync(TestOperations.Register); var build = await f.CreateBuildRequestAsync();
        Guid personal = Guid.NewGuid(), workspace = Guid.NewGuid(), other = Guid.NewGuid();
        var created = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        long revision;
        await using (var db = f.Identity.TenantDb())
        {
            revision = (await db.Repositories.SingleAsync(ct)).Revision;
            db.SavedRepositoryContexts.AddRange(
                new() { TenantId = f.Identity.Tenant, ContextId = personal, ActorId = f.Identity.Actor, Name = "Mine", CreatedAt = created, ChangedAt = created },
                new() { TenantId = f.Identity.Tenant, ContextId = workspace, Name = "Shared", CreatedAt = created, ChangedAt = created },
                new() { TenantId = f.Identity.Tenant, ContextId = other, Name = "Empty", CreatedAt = created, ChangedAt = created });
            await db.SaveAuthorityAsync();
            db.SavedContextRepositories.AddRange(new() { TenantId = f.Identity.Tenant, ContextId = personal, RepositoryId = build.RepositoryId },
                new() { TenantId = f.Identity.Tenant, ContextId = workspace, RepositoryId = build.RepositoryId });
            await db.SaveAuthorityAsync();
        }
        await f.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = build.RepositoryId, ExpectedRevision = revision }, f.Identity.Authority, ct);
        await using var check = f.Identity.TenantDb();
        Assert.Empty(await check.SavedContextRepositories.ToArrayAsync(ct));
        var contexts = await check.SavedRepositoryContexts.ToDictionaryAsync(x => x.ContextId, ct);
        Assert.All([contexts[personal], contexts[workspace]], x => Assert.Equal((3L, true), (x.Revision, x.ChangedAt > created)));
        Assert.Equal((1L, created), (contexts[other].Revision, contexts[other].ChangedAt));
        Assert.Equal("""{"savedContexts":2}""", AuditJson.Canonical((await check.AuditEvents.SingleAsync(x => x.Action == "catalog.repository.deleted", ct)).Detail));
    }
}
