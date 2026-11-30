using Corfedo.Data.Entities.Fleet;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Postgres;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Corfedo.Testing.Audit;
using Npgsql;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Fleet.Controller;

[Trait("Category", "Integration")]
public sealed class FleetPublicationTests
{
    [Fact]
    public async Task Concurrent_controllers_assign_and_publish_once()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        var assigned = await Task.WhenAll(f.ReconcileAsync(build), f.ReconcileAsync(build));
        Assert.Single(assigned, x => x);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        long beforePublication;
        await using (var before = f.Forge.Identity.TenantDb())
            beforePublication = (await before.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision;
        var published = await Task.WhenAll(f.PublishAsync(build), f.PublishAsync(build)); Assert.Single(published, x => x);
        await using var db = f.Forge.Identity.TenantDb();
        var commit = (await db.IndexBuilds.SingleAsync(TestContext.Current.CancellationToken)).PinnedCommit;
        Assert.Equal($$"""{"commit":"{{commit}}"}""", AuditJson.Canonical(Assert.Single(await db.AuditEvents.Where(x => x.Action == "serving.build.published")
            .ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)).Detail));
        Assert.Equal(beforePublication + 1, (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
    }

    [Fact]
    public async Task Full_snapshot_uses_accepted_references_survives_control_restart_and_removes_deleted_placements()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        var empty = await f.SnapshotAsync(node); Assert.Empty(empty.Search); Assert.True(empty.SnapshotRevision > 0);
        Assert.True(await f.ReconcileAsync(build)); var desired = await f.SnapshotAsync(node);
        Assert.Equal(2, desired.Search.Count); Assert.All(desired.Search, p => Assert.Equal("shared", p.Artifact.Location.Backend));
        Assert.True(desired.SnapshotRevision > empty.SnapshotRevision);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var stream = f.Client.WatchAssignments(new() { Node = node.Node }, f.Control.Headers(NodeRole.Search), cancellationToken: timeout.Token))
            Assert.Equal(desired, await stream.ResponseStream.ReadSetAsync(timeout.Token));
        await f.Control.RestartAsync(); Assert.Equal(desired, await f.SnapshotAsync(node)); Assert.False(await f.ReconcileAsync(build));
        await f.ReportAsync(ServingFixture.Ready(desired)); Assert.True(await f.PublishAsync(build));
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var repository = await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); repository.Lifecycle = RepositoryLifecycle.Deleting; await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.True(await f.ReconcileAsync(build)); var removed = await f.SnapshotAsync(node);
        Assert.Empty(removed.Search); Assert.True(removed.SnapshotRevision > desired.SnapshotRevision);
        await f.ReportAsync(ServingFixture.Ready(desired)); Assert.False(await f.PublishAsync(build));
        await using var check = f.Forge.Identity.TenantDb(); Assert.Empty(await check.DesiredPlacements.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.ObservedPlacements.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("missing")][InlineData("revision")][InlineData("unknown")][InlineData("duplicate")][InlineData("loading")][InlineData("snapshot")]
    public async Task Inexact_or_incomplete_reports_cannot_publish(string fault)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node); var report = ServingFixture.Ready(snapshot);
        switch (fault)
        {
            case "missing": report.Artifacts.RemoveAt(0); break;
            case "revision": report.Artifacts[0].AssignmentRevision++; break;
            case "unknown": report.Artifacts[0].ArtifactId = EngineGuid.ToBytes(Guid.NewGuid()); break;
            case "duplicate": report.Artifacts.Add(report.Artifacts[0].Clone()); break;
            case "loading": report.Artifacts[0].State = PlacementState.Loading; break;
            case "snapshot": report.SnapshotRevision--; break;
        }
        await f.ReportAsync(report); Assert.False(await f.PublishAsync(build));
        await using (var db = f.Forge.Identity.TenantDb()) Assert.Null((await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
        await f.ReportAsync(ServingFixture.Ready(snapshot)); Assert.True(await f.PublishAsync(build));
    }

    [Fact]
    public async Task Current_incomplete_report_revokes_prior_ready_observations()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node); await f.ReportAsync(ServingFixture.Ready(snapshot));
        var incomplete = ServingFixture.Ready(snapshot); incomplete.Artifacts.RemoveAt(0);
        await f.ReportAsync(incomplete); Assert.False(await f.PublishAsync(build));
    }

    [Fact]
    public async Task New_incarnation_requires_new_exact_readiness_and_fences_old_reports()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node); await f.ReportAsync(ServingFixture.Ready(snapshot));
        var next = await f.RegisterSearchAsync(); Assert.False(await f.PublishAsync(build));
        Assert.False((await f.Client.ReportReadinessAsync(ServingFixture.Ready(snapshot), f.Control.Headers(NodeRole.Search), cancellationToken: TestContext.Current.CancellationToken)).IncarnationAccepted);
        var current = await f.SnapshotAsync(next); Assert.True(current.SnapshotRevision > snapshot.SnapshotRevision);
        await f.ReportAsync(ServingFixture.Ready(current)); Assert.True(await f.PublishAsync(build));
    }

    [Theory]
    [InlineData("expired")][InlineData("stopped")][InlineData("incompatible")]
    public async Task Unhealthy_or_incompatible_node_cannot_publish(string fault)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        if (fault == "expired")
        {
            await using var db = f.Forge.Identity.SystemDb();
            await db.EngineNodes.Where(x => x.NodeId == node.Node.NodeId).ExecuteUpdateAsync(update =>
                update.SetProperty(x => x.LastHeartbeatAt, DateTimeOffset.UtcNow.AddSeconds(-31)), cancellationToken: TestContext.Current.CancellationToken);
        }
        else if (fault == "stopped")
            Assert.Equal(LifecycleDecision.Accepted, (await f.Control.Client.StopNodeAsync(new() { Node = node.Node }, f.Control.Headers(NodeRole.Search), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        else
        {
            await using var db = f.Forge.Identity.SystemDb(); var stored = await db.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, cancellationToken: TestContext.Current.CancellationToken);
            stored.ArtifactFormat = 2; await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.False(await f.PublishAsync(build));
    }

    // Replacement on another node (the serving node has no room for both builds) must preserve serving, reject a superseded target and
    // retain the former serving copy until its absolute retirement plus the maximum read deadline.
    [Fact]
    public async Task Replacement_prepares_on_another_node_preserves_serving_and_publishes_only_the_current_complete_target()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var firstNode = await f.RegisterSearchAsync(); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode))); Assert.True(await f.PublishAsync(first));
        await f.FillNodeAsync(firstNode);
        var second = await f.AcceptAsync(); Assert.False(await f.ReconcileAsync(second)); Assert.False(await f.PublishAsync(second));
        var secondNode = await f.RegisterSearchAsync("dev-search-2"); Assert.True(await f.ReconcileAsync(second));
        Assert.All((await f.SnapshotAsync(firstNode)).Search, x => Assert.Equal(EngineGuid.ToBytes(first.TargetBuildId), x.Artifact.Content.Build.BuildId));
        await using (var db = f.Forge.Identity.TenantDb()) Assert.Equal(first.TargetBuildId, (await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
        var ready = ServingFixture.Ready(await f.SnapshotAsync(secondNode)); ready.Artifacts[0].State = PlacementState.Loading;
        await f.ReportAsync(ready); Assert.False(await f.PublishAsync(second));
        ready.Artifacts[0].State = PlacementState.Ready; await f.ReportAsync(ready);
        var third = await f.AcceptAsync(); Assert.False(await f.PublishAsync(second));
        await f.ReconcileAsync(third); await f.ReconcileAsync(third);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(secondNode))); Assert.True(await f.PublishAsync(third));
        await f.ReconcileAsync(third); Assert.NotEmpty((await f.SnapshotAsync(firstNode)).Search);
        // Controlled database history represents retirement; no elapsed 300-second wait is claimed.
        await RetireAsync(TimeSpan.FromSeconds(1)); Assert.NotEmpty((await f.SnapshotAsync(firstNode)).Search);
        await RetireAsync(TimeSpan.FromMilliseconds(Corfedo.Contracts.Search.CodeReadLimits.MaximumDeadlineMilliseconds + 1000)); Assert.Empty((await f.SnapshotAsync(firstNode)).Search);
        await using var check = f.Forge.Identity.TenantDb(); Assert.Equal(third.TargetBuildId, (await check.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);

        async Task RetireAsync(TimeSpan ago)
        {
            await using (var db = f.Forge.Identity.TenantDb())
                await db.RepositoryPublications.ExecuteUpdateAsync(u => u.SetProperty(x => x.RetainUntil, DateTimeOffset.UtcNow - ago), cancellationToken: TestContext.Current.CancellationToken);
            await f.ReconcileAsync(third);
        }
    }

    [Fact]
    public async Task Publication_audit_revision_and_change_roll_back_with_the_serving_pointer()
    {
        var armed = false;
        // The faulted save is the cutover's, which writes the publication; the run's completion that follows it commits.
        var fault = new RollbackAfterSave(async (db, ct) =>
        {
            Assert.NotNull((await db.RepositoryPublications.SingleAsync(ct)).ServingBuildId);
            Assert.Single(await db.AuditEvents.Where(x => x.Action == "serving.build.published").ToArrayAsync(ct));
            Assert.True(await RoutingChanges(db).AnyAsync(ct));
        }, db => armed && db.ChangeTracker.Entries<RepositoryPublication>().Any());
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, fault); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node); await f.ReportAsync(ServingFixture.Ready(snapshot));
        long revision;
        await using (var db = f.Forge.Identity.TenantDb()) revision = (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision;
        armed = true; await Assert.ThrowsAsync<InjectedCommitFailure>(() => f.PublishAsync(build)); Assert.True(fault.Observed);
        armed = false;
        await using (var db = f.Forge.Identity.TenantDb())
        {
            Assert.Null((await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId); Assert.Equal(revision, (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
            Assert.Empty(await db.AuditEvents.Where(x => x.Action == "serving.build.published").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.False(await RoutingChanges(db).AnyAsync(x => x.Revision > revision, cancellationToken: TestContext.Current.CancellationToken));
        }
        Assert.Equal(snapshot, await f.SnapshotAsync(node)); Assert.True(await f.PublishAsync(build));
        await using (var db = f.Forge.Identity.TenantDb())
            Assert.True(await RoutingChanges(db).AnyAsync(x => x.Revision > revision && x.Key == build.RepositoryId.ToString(), cancellationToken: TestContext.Current.CancellationToken));
    }

    private static IQueryable<Corfedo.Data.Entities.System.ChangeFeedEntry> RoutingChanges(Corfedo.Data.Context.CorfedoDbContext db) =>
        db.ChangeFeed.IgnoreQueryFilters([Corfedo.Data.Context.CorfedoQueryFilters.InstallationAccess])
            .Where(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.Routing);

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task PostgreSQL_rejects_placement_ownership_mismatch(bool otherTenant)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        var other = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, otherTenant ? f.Forge.Identity.OtherTenant : null, "other");
        await using var db = f.Forge.Identity.SystemDb();
        db.DesiredPlacements.Add(new() { NodeId = node.Node.NodeId, BuildId = build.TargetBuildId, RepositoryId = other,
            TenantId = otherTenant ? f.Forge.Identity.OtherTenant : f.Tenant, Kind = Data.Entities.Indexing.IndexArtifactKind.Shard, Ordinal = 0, AssignmentRevision = 1 });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public async Task Fleet_transport_requires_search_bearer_authority()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var error = await Assert.ThrowsAsync<RpcException>(async () => await f.Client.ReportReadinessAsync(new() { Node = node.Node, SnapshotRevision = 1 }, f.Control.Headers(), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
    }
}
