using Corfedo.Features.Fleet.Nodes;
using Corfedo.Testing.Postgres;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Fleet.Serving;

[Trait("Category", "Integration")]
public sealed class ReadinessWatermarkTests
{
    // A failed readiness commit must roll back watermark, observations and node authority together.
    [Fact]
    public async Task Readiness_commit_failure_preserves_unqualified_node_and_empty_observations()
    {
        var armed = false;
        var fault = new RollbackAfterSave(async (db, ct) =>
        {
            Assert.NotNull((await db.NodeManifests.SingleAsync(ct)).LastReadinessAt);
        }, _ => armed);
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, fault);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var report = ServingFixture.Ready(await f.SnapshotAsync(node));
        long authority;
        await using (var db = f.Forge.Identity.SystemDb())
            authority = (await db.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, cancellationToken: TestContext.Current.CancellationToken)).AuthorityRevision;
        armed = true;
        await Assert.ThrowsAsync<InjectedCommitFailure>(() => f.Control.Destination.InvokeSystemAsync(new ObserveEngineReadiness { Caller = EngineControlFixture.Caller(report.Node, NodeRole.Search), Input = report }, cancellationToken: TestContext.Current.CancellationToken).AsTask());
        armed = false;
        Assert.True(fault.Observed);
        await using var check = f.Forge.Identity.SystemDb();
        Assert.Null((await check.NodeManifests.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).LastReadinessAt);
        Assert.Equal(authority, (await check.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, cancellationToken: TestContext.Current.CancellationToken)).AuthorityRevision);
        await using var tenant = f.Forge.Identity.TenantDb(); Assert.Empty(await tenant.ObservedPlacements.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(await f.PublishAsync(build));
        await f.ReportAsync(report); Assert.True(await f.PublishAsync(build));
    }

    // A node that refused a snapshot keeps reporting the one it holds with the refusal; Control stores the refusal and clears it when a later
    // report has none. The held snapshot qualifies the placements assigned up to its revision, none of the refused snapshot's.
    [Fact]
    public async Task A_refused_snapshot_is_stored_and_cleared_by_a_report_without_a_refusal()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node);
        Assert.True(snapshot.SnapshotRevision > 1);
        var refusing = ServingFixture.Ready(snapshot);
        refusing.SnapshotRevision = snapshot.SnapshotRevision - 1;
        refusing.Refusal = new AssignmentRefusal { SnapshotRevision = snapshot.SnapshotRevision,
            Diagnostic = new Diagnostic { Code = "authority-capacity", Message = "authority records exceed the node's capacity" } };
        await f.ReportAsync(refusing);
        DateTimeOffset? refusedAt;
        await using (var db = f.Forge.Identity.SystemDb())
        {
            var manifest = await db.NodeManifests.SingleAsync(x => x.NodeId == node.Node.NodeId, ct);
            Assert.Equal((long)snapshot.SnapshotRevision, manifest.RefusedRevision);
            Assert.Equal("authority-capacity", manifest.RefusalCode); Assert.Equal("authority records exceed the node's capacity", manifest.RefusalMessage);
            Assert.NotNull(manifest.RefusedAt); Assert.Equal((long)refusing.SnapshotRevision, manifest.ReadinessRevision);
            refusedAt = manifest.RefusedAt;
        }
        await f.ReportAsync(refusing);
        await using (var db = f.Forge.Identity.SystemDb())
            Assert.Equal(refusedAt, (await db.NodeManifests.SingleAsync(x => x.NodeId == node.Node.NodeId, ct)).RefusedAt);

        await f.ReportAsync(ServingFixture.Ready(snapshot));
        await using var check = f.Forge.Identity.SystemDb();
        var cleared = await check.NodeManifests.SingleAsync(x => x.NodeId == node.Node.NodeId, ct);
        Assert.Null(cleared.RefusedRevision); Assert.Null(cleared.RefusalCode); Assert.Null(cleared.RefusalMessage); Assert.Null(cleared.RefusedAt);
        Assert.Equal(EngineGuid.FromBytes(node.Node.Incarnation), cleared.ReadinessIncarnation);
    }

    // A report is bounded by the assignments the node registered: 5,000 entries from a node accepting 16,384 are observed, and entries
    // beyond that are invalid.
    [Fact]
    public async Task A_report_is_bounded_by_the_assignments_of_its_node()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(assignments: 16384); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build);
        var report = ServingFixture.Ready(await f.SnapshotAsync(node));
        void Extend(int count)
        {
            while (report.Artifacts.Count < count)
            {
                var extra = report.Artifacts[0].Clone(); extra.ArtifactId = EngineGuid.ToBytes(Guid.NewGuid());
                report.Artifacts.Add(extra);
            }
        }
        Extend(5000);
        Assert.Equal(1UL, await f.ReportAsync(report));
        Extend(16385);
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => f.Control.Destination.InvokeSystemAsync(new ObserveEngineReadiness
            { Caller = EngineControlFixture.Caller(report.Node, NodeRole.Search), Input = report }, cancellationToken: ct).AsTask());
        Assert.Equal(FailureCode.InvalidArgument, failure.Code); Assert.Equal("Readiness exceeds the node's assignments.", failure.Message);
        await using var check = f.Forge.Identity.SystemDb();
        Assert.Equal(1, (await check.NodeManifests.SingleAsync(x => x.NodeId == node.Node.NodeId, ct)).ReadinessGeneration);
    }

    // A full exact report renews freshness even after expiry; unchanged state must not churn authority or assignments.
    [Fact]
    public async Task Exact_repeat_renews_watermark_without_structural_revision_changes()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node);
        await f.ReportAsync(ServingFixture.Ready(snapshot));
        long authority;
        await using (var db = f.Forge.Identity.SystemDb())
        {
            authority = (await db.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, cancellationToken: TestContext.Current.CancellationToken)).AuthorityRevision;
            await db.NodeManifests.Where(x => x.NodeId == node.Node.NodeId).ExecuteUpdateAsync(u =>
                u.SetProperty(x => x.LastReadinessAt, DateTimeOffset.UtcNow.AddSeconds(-31)), cancellationToken: TestContext.Current.CancellationToken);
        }
        await f.ReportAsync(ServingFixture.Ready(snapshot));
        await using var check = f.Forge.Identity.SystemDb();
        var manifest = await check.NodeManifests.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(EngineGuid.FromBytes(node.Node.Incarnation), manifest.ReadinessIncarnation);
        Assert.Equal((long)snapshot.SnapshotRevision, manifest.ReadinessRevision);
        Assert.True(manifest.LastReadinessAt > DateTimeOffset.UtcNow.AddSeconds(-5));
        Assert.Equal(authority, (await check.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, cancellationToken: TestContext.Current.CancellationToken)).AuthorityRevision);
        Assert.Equal(snapshot, await f.SnapshotAsync(node));
        Assert.True(await f.PublishAsync(build));
    }

    // A shard placement stores the diagnostic its report carries; a malformed diagnostic makes the report inexact.
    [Fact]
    public async Task Shard_diagnostic_is_stored_and_a_malformed_one_is_rejected()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node);
        var report = ServingFixture.Ready(snapshot); report.Artifacts[0].State = PlacementState.Loading;
        report.Artifacts[0].Diagnostics.Add(new Diagnostic { Code = "artifact-storage", Message = "artifact storage unavailable; retrying" });
        await f.ReportAsync(report);
        await using var system = f.Forge.Identity.SystemDb();
        var artifact = EngineGuid.FromBytes(report.Artifacts[0].ArtifactId);
        var stored = await (from o in system.ObservedPlacements.AsNoTracking() join a in system.IndexArtifacts.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation])
                                on new { o.BuildId, o.Kind, o.Ordinal } equals new { a.BuildId, a.Kind, a.Ordinal }
                            where a.ArtifactId == artifact select o).SingleAsync(ct);
        Assert.Equal((ObservedPlacementState.Loading, "artifact-storage"), (stored.State, stored.DiagnosticCode)); Assert.NotNull(stored.FailureObservedAt);
        report.Artifacts[0].Diagnostics[0].Message = "line\nbreak";
        await f.ReportAsync(report);
        Assert.Null((await system.NodeManifests.AsNoTracking().SingleAsync(ct)).LastReadinessAt);
        Assert.False(await system.ObservedPlacements.AnyAsync(o => o.BuildId == stored.BuildId && o.Kind == stored.Kind && o.Ordinal == stored.Ordinal, ct));
    }

    // Every malformed current full report removes its qualification; prior READY entries cannot permit publication.
    [Theory]
    [InlineData("missing")][InlineData("duplicate")][InlineData("extra")]
    [InlineData("unknown-state")][InlineData("unknown-id")]
    public async Task Inexact_current_report_invalidates_watermark_and_prior_ready_authority(string fault)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node);
        await f.ReportAsync(ServingFixture.Ready(snapshot));
        long authority;
        await using (var db = f.Forge.Identity.SystemDb())
            authority = (await db.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, cancellationToken: TestContext.Current.CancellationToken)).AuthorityRevision;
        var report = ServingFixture.Ready(snapshot);
        switch (fault)
        {
            case "missing": report.Artifacts.RemoveAt(0); break;
            case "duplicate": report.Artifacts.Add(report.Artifacts[0].Clone()); break;
            case "extra":
                var extra = report.Artifacts[0].Clone(); extra.ArtifactId = EngineGuid.ToBytes(Guid.NewGuid());
                report.Artifacts.Add(extra); break;
            case "unknown-state": report.Artifacts[0].State = (PlacementState)999; break;
            case "unknown-id": report.Artifacts[0].ArtifactId = EngineGuid.ToBytes(Guid.NewGuid()); break;
        }
        await f.ReportAsync(report);
        await using var check = f.Forge.Identity.SystemDb();
        var manifest = await check.NodeManifests.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(manifest.ReadinessIncarnation); Assert.Null(manifest.ReadinessRevision); Assert.Null(manifest.LastReadinessAt);
        Assert.True((await check.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, cancellationToken: TestContext.Current.CancellationToken)).AuthorityRevision > authority);
        Assert.False(await f.PublishAsync(build));
        await f.ReportAsync(ServingFixture.Ready(snapshot)); Assert.True(await f.PublishAsync(build));
    }

    // Heartbeats and delayed snapshots cannot refresh full readiness; a new incarnation starts with no watermark.
    [Fact]
    public async Task Heartbeat_stale_snapshot_and_reincarnation_do_not_inherit_readiness()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node);
        await f.ReportAsync(ServingFixture.Ready(snapshot));
        DateTimeOffset? reported;
        await using (var db = f.Forge.Identity.SystemDb()) reported = (await db.NodeManifests.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).LastReadinessAt;
        await f.Control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, f.Headers(node.Node.NodeId), cancellationToken: TestContext.Current.CancellationToken);
        var stale = ServingFixture.Ready(snapshot); stale.SnapshotRevision--;
        await f.ReportAsync(stale);
        await using (var db = f.Forge.Identity.SystemDb()) Assert.Equal(reported, (await db.NodeManifests.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).LastReadinessAt);
        await f.RegisterSearchAsync();
        Assert.False((await f.Client.ReportReadinessAsync(ServingFixture.Ready(snapshot), f.Headers(node.Node.NodeId), cancellationToken: TestContext.Current.CancellationToken)).IncarnationAccepted);
        await using var check = f.Forge.Identity.SystemDb(); Assert.Null((await check.NodeManifests.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).LastReadinessAt);
        Assert.False(await f.PublishAsync(build));
    }

    // Full exact observations can include Loading; the watermark records coverage and must not manufacture READY.
    [Fact]
    public async Task Exact_mixed_states_qualify_report_coverage_but_not_a_complete_ready_replica()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node);
        var report = ServingFixture.Ready(snapshot); report.Artifacts[0].State = PlacementState.Loading;
        await f.ReportAsync(report);
        await using var check = f.Forge.Identity.SystemDb(); Assert.NotNull((await check.NodeManifests.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).LastReadinessAt);
        await using var tenant = f.Forge.Identity.TenantDb();
        Assert.Single(await tenant.ObservedPlacements.Where(x => x.State == ObservedPlacementState.Ready).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await tenant.ObservedPlacements.Where(x => x.State == ObservedPlacementState.Loading).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(await f.PublishAsync(build));
    }

    // Readiness is per placement: another repository's assignment moves the node's snapshot revision past the watermark without
    // delaying a repository whose placements the watermark covers, and publication itself leaves node assignments unchanged.
    [Fact]
    public async Task Another_repositorys_assignment_does_not_delay_a_covered_publication()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first);
        var generation = await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        f.Forge.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)], HasMore = false };
        await using (var db = f.Forge.Identity.TenantDb())
            await f.Forge.DiscoverAsync(await db.DiscoveryRules.SingleAsync(TestContext.Current.CancellationToken));
        long other;
        await using (var db = f.Forge.Identity.TenantDb())
            other = (await db.Repositories.SingleAsync(x => x.ExternalRepositoryId == "43", TestContext.Current.CancellationToken)).RepositoryId;
        f.Forge.BuildRepository = ForgeTestFixture.Repository(43); var second = await f.AcceptAsync(other);
        Assert.True(await f.ReconcileAsync(second));
        var assigned = await f.SnapshotAsync(node);
        await using (var db = f.Forge.Identity.SystemDb())
        {
            var manifest = await db.NodeManifests.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
            Assert.True(manifest.Revision > manifest.ReadinessRevision);
        }

        Assert.True(await f.PublishAsync(first));
        Assert.Equal(assigned, await f.SnapshotAsync(node));
        // The second repository's placements were assigned after the watermark's revision, so the earlier report does not cover them.
        Assert.False(await f.PublishAsync(second));
        // The accepted report's generation still renews the lease while the node has not reported the newer snapshot.
        await f.ExpireReadinessAsync(node);
        await f.HeartbeatAsync(node, 1, generation);
        await using (var db = f.Forge.Identity.SystemDb())
            Assert.True((await db.NodeManifests.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).LastReadinessAt > DateTimeOffset.UtcNow.AddSeconds(-5));
        await f.ReportAsync(ServingFixture.Ready(assigned));
        Assert.True(await f.PublishAsync(second));
    }

    // Under churn a node reports a snapshot the manifest has already moved past. The report covers the placements assigned at or before
    // its revision: it sets the watermark there, records their observations and returns a generation that heartbeats renew.
    [Fact]
    public async Task A_report_behind_the_manifest_qualifies_the_placements_it_covers()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first);
        var behind = await f.SnapshotAsync(node);
        f.Forge.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)], HasMore = false };
        await using (var db = f.Forge.Identity.TenantDb())
            await f.Forge.DiscoverAsync(await db.DiscoveryRules.SingleAsync(TestContext.Current.CancellationToken));
        long other;
        await using (var db = f.Forge.Identity.TenantDb())
            other = (await db.Repositories.SingleAsync(x => x.ExternalRepositoryId == "43", TestContext.Current.CancellationToken)).RepositoryId;
        f.Forge.BuildRepository = ForgeTestFixture.Repository(43); var second = await f.AcceptAsync(other);
        Assert.True(await f.ReconcileAsync(second));
        var head = await f.SnapshotAsync(node);
        Assert.True(head.SnapshotRevision > behind.SnapshotRevision);

        var generation = await f.ReportAsync(ServingFixture.Ready(behind));
        Assert.NotEqual(0UL, generation);
        await using (var db = f.Forge.Identity.SystemDb())
            Assert.Equal((long)behind.SnapshotRevision, (await db.NodeManifests.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).ReadinessRevision);
        Assert.True(await f.PublishAsync(first));
        Assert.False(await f.PublishAsync(second));
        await f.ExpireReadinessAsync(node);
        await f.HeartbeatAsync(node, 1, generation);
        await using (var db = f.Forge.Identity.SystemDb())
            Assert.True((await db.NodeManifests.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).LastReadinessAt > DateTimeOffset.UtcNow.AddSeconds(-5));

        // A report behind the watermark changes nothing; the report at the manifest revision covers the rest.
        var older = ServingFixture.Ready(behind); older.SnapshotRevision--;
        Assert.Equal(0UL, await f.ReportAsync(older));
        await f.ReportAsync(ServingFixture.Ready(head));
        Assert.True(await f.PublishAsync(second));
    }

    // Under sustained churn the manifest moves on before every report, so the node never reports its head. Each report one or two
    // revisions behind still returns a generation that heartbeats renew, keeps readiness fresh and records the placements it covers as
    // Ready, so their builds publish while newer ones wait for a later report.
    [Fact]
    public async Task Reports_trailing_a_moving_manifest_keep_readiness_fresh_and_observe_covered_placements()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync();
        long[] others = [43, 44, 45, 46, 47, 48];
        f.Forge.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), .. others.Select(x => ForgeTestFixture.Repository(x))], HasMore = false };
        await using (var db = f.Forge.Identity.TenantDb())
            await f.Forge.DiscoverAsync(await db.DiscoveryRules.SingleAsync(ct));
        List<FleetRepository> builds = [await f.AcceptAsync()];
        Assert.True(await f.ReconcileAsync(builds[0]));
        List<AssignmentSnapshot> snapshots = [await f.SnapshotAsync(node)];
        var published = 0; ulong sequence = 0;
        for (var step = 0; step < others.Length; step++)
        {
            long repository;
            await using (var db = f.Forge.Identity.TenantDb())
                repository = (await db.Repositories.SingleAsync(x => x.ExternalRepositoryId == others[step].ToString(), ct)).RepositoryId;
            f.Forge.BuildRepository = ForgeTestFixture.Repository(others[step]);
            builds.Add(await f.AcceptAsync(repository));
            Assert.True(await f.ReconcileAsync(builds[^1]));
            snapshots.Add(await f.SnapshotAsync(node));
            Assert.True(snapshots[^1].SnapshotRevision > snapshots[^2].SnapshotRevision);

            var lag = 1 + step % 2;
            var covered = snapshots.Count - 1 - lag;
            var reported = snapshots[covered];
            if (step > 0) await f.ExpireReadinessAsync(node);
            var generation = await f.ReportAsync(ServingFixture.Ready(reported));
            Assert.NotEqual(0UL, generation);
            await using (var db = f.Forge.Identity.SystemDb())
            {
                var manifest = await db.NodeManifests.AsNoTracking().SingleAsync(ct);
                Assert.True(manifest.Revision > (long)reported.SnapshotRevision);
                Assert.Equal((long)reported.SnapshotRevision, manifest.ReadinessRevision);
                Assert.True(manifest.LastReadinessAt > DateTimeOffset.UtcNow.AddSeconds(-5));
            }

            // The generation renews the lease while the manifest stays ahead of the report.
            await f.ExpireReadinessAsync(node);
            await f.HeartbeatAsync(node, ++sequence, generation);
            await using (var db = f.Forge.Identity.SystemDb())
                Assert.True((await db.NodeManifests.AsNoTracking().SingleAsync(ct)).LastReadinessAt > DateTimeOffset.UtcNow.AddSeconds(-5));

            await using (var db = f.Forge.Identity.TenantDb())
            {
                var expected = await db.DesiredPlacements.AsNoTracking().Where(x => x.AssignmentRevision <= (long)reported.SnapshotRevision)
                    .Select(x => new { x.BuildId, x.Kind, x.Ordinal }).ToArrayAsync(ct);
                var ready = await db.ObservedPlacements.AsNoTracking().Where(x => x.State == ObservedPlacementState.Ready)
                    .Select(x => new { x.BuildId, x.Kind, x.Ordinal }).ToArrayAsync(ct);
                Assert.Equal(2 * (covered + 1), expected.Length);
                Assert.Equal(expected.OrderBy(x => x.BuildId).ThenBy(x => x.Ordinal), ready.OrderBy(x => x.BuildId).ThenBy(x => x.Ordinal));
            }
            for (; published <= covered; published++) Assert.True(await f.PublishAsync(builds[published]));
            Assert.False(await f.PublishAsync(builds[^1]));
        }
    }
}
