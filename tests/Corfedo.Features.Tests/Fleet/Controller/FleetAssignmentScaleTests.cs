using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Reconciliation;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Controller;

// A node with 13,000 shard entries. The rows are seeded with SQL; no engine loads them.
[Trait("Category", "Integration")]
public sealed class FleetAssignmentScaleTests
{
    private const int Shards = 13_000;

    // The set travels in five parts that assemble to the assignments Control reads, and a readiness report of every artifact ID sets the
    // watermark. Fits counts the entries against the node's count.
    [Fact]
    public async Task An_E1_set_travels_in_parts_and_its_readiness_sets_the_watermark()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(assignments: 16_384);
        await SeedAsync(f, node, Shards);
        await using var db = f.Forge.Identity.SystemDb();
        var snapshot = await f.SnapshotAsync(node);
        Assert.Equal(Shards, snapshot.Search.Count);
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var watch = f.Client.WatchAssignments(new() { Node = node.Node }, f.Headers(node.Node.NodeId), cancellationToken: timeout.Token);
            var parts = new List<AssignmentPart>();
            do
            {
                Assert.True(await watch.ResponseStream.MoveNext(timeout.Token));
                parts.Add(watch.ResponseStream.Current);
            } while (parts[^1].Part + 1 < parts[^1].PartCount);
            var set = new AssignmentSnapshot { Node = parts[0].Node, SnapshotRevision = parts[0].SnapshotRevision };
            foreach (var part in parts) set.Search.Add(part.Search);
            Assert.True(parts.Count == 5, $"{parts.Count} parts of {string.Join(", ", parts.Select(x => x.CalculateSize()))} bytes");
            Assert.All(parts, x => Assert.InRange(x.CalculateSize(), 1, EngineLimits.PartBytes));
            Assert.Equal(snapshot, set);
        }

        var report = ServingFixture.Ready(snapshot);
        Assert.Single(EngineFleetCalls.Parts(report));
        var generation = await f.ReportAsync(report);
        var manifest = await db.NodeManifests.AsNoTracking().SingleAsync(x => x.NodeId == node.Node.NodeId, ct);
        Assert.Equal(((long)generation, (long)snapshot.SnapshotRevision), (manifest.ReadinessGeneration, manifest.ReadinessRevision!.Value));

        // At a count of 13,000, the node keeps its entries but takes no further entry.
        await db.EngineNodes.Where(x => x.NodeId == node.Node.NodeId).ExecuteUpdateAsync(u => u.SetProperty(x => x.MaximumAssignments, Shards), ct);
        var engine = await db.EngineNodes.AsNoTracking().SingleAsync(x => x.NodeId == node.Node.NodeId, ct);
        var shards = snapshot.Search.ToArray();
        Assert.True(await NodeAssignments.FitsRepositoryAsync(db, engine, f.RepositoryId, shards, ct));
        Assert.False(await NodeAssignments.FitsRepositoryAsync(db, engine, f.RepositoryId, [.. shards, shards[0]], ct));
        Assert.True(await NodeAssignments.FitsRepositoryAsync(db, engine, f.RepositoryId + 1_000, [], ct));
        Assert.False(await NodeAssignments.FitsRepositoryAsync(db, engine, f.RepositoryId + 1_000, [shards[0]], ct));
    }

    // Churn measurement: 16,384 shard entries, while one entry changes one and then two times per
    // second for CORFEDO_E1_CHURN_SECONDS (default 60) each. The node reports every set it receives and heartbeats every 5 s, as an
    // engine does. Control must accept the reports with a non-zero generation, renew readiness on heartbeats, and accept reports
    // within 30 s of each other.
    [Fact(Explicit = true)]
    public async Task Readiness_stays_current_at_one_and_two_set_changes_per_second()
    {
        var ct = TestContext.Current.CancellationToken;
        var seconds = int.Parse(Environment.GetEnvironmentVariable("CORFEDO_E1_CHURN_SECONDS") ?? "60", System.Globalization.CultureInfo.InvariantCulture);
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(assignments: 16_384);
        var id = node.Node.NodeId;
        var build = await SeedAsync(f, node, EngineLimits.MaxNodeAssignments);
        var initial = await f.SnapshotAsync(node);
        Assert.Equal(EngineLimits.MaxNodeAssignments, initial.Search.Count);
        await using var db = f.Forge.Identity.SystemDb();
        long current = (long)initial.SnapshotRevision;
        ulong generation = 0;
        var changes = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var accepted = new System.Collections.Concurrent.ConcurrentQueue<(DateTimeOffset At, long Revision, ulong Generation)>();
        // The node: it assembles each set from its parts and reports it.
        var reader = Task.Run(async () =>
        {
            using var watch = f.Client.WatchAssignments(new() { Node = node.Node }, f.Headers(id), cancellationToken: stop.Token);
            var parts = new List<AssignmentPart>();
            try
            {
                while (await watch.ResponseStream.MoveNext(stop.Token))
                {
                    parts.Add(watch.ResponseStream.Current);
                    if (parts[^1].Part + 1 < parts[^1].PartCount) continue;
                    var set = new AssignmentSnapshot { Node = parts[0].Node, SnapshotRevision = parts[0].SnapshotRevision };
                    foreach (var part in parts) set.Search.Add(part.Search);
                    parts.Clear();
                    var response = await f.Client.ReportReadinessAsync(ServingFixture.Ready(set), f.Headers(id), stop.Token);
                    Assert.True(response.IncarnationAccepted);
                    Assert.NotEqual(0UL, response.ReadinessGeneration);
                    Volatile.Write(ref generation, response.ReadinessGeneration);
                    accepted.Enqueue((DateTimeOffset.UtcNow, (long)set.SnapshotRevision, response.ReadinessGeneration));
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
        }, ct);
        var sequence = 1UL;
        foreach (var rate in new[] { 1, 2 })
        {
            var started = DateTimeOffset.UtcNow; var deadline = started + TimeSpan.FromSeconds(seconds);
            var nextHeartbeat = started + TimeSpan.FromSeconds(5);
            var (count, last, gap, lag, heartbeats, renewed) = (0, started, TimeSpan.Zero, 0L, 0, 0);
            using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1) / rate);
            while (DateTimeOffset.UtcNow < deadline && await tick.WaitForNextTickAsync(ct))
            {
                // Control places one entry anew: the node's manifest revision advances and the entry takes it as its assignment revision.
                var ordinal = changes++ % EngineLimits.MaxNodeAssignments;
                current = (await db.Database.SqlQuery<long>($"""
                    WITH bumped AS (UPDATE serving.node_manifests SET "Revision" = "Revision" + 1 WHERE "NodeId" = {id} RETURNING "Revision")
                    UPDATE serving.desired_placements SET "AssignmentRevision" = (SELECT "Revision" FROM bumped)
                    WHERE "NodeId" = {id} AND "BuildId" = {build.TargetBuildId} AND "Kind" = 1 AND "Ordinal" = {ordinal}
                    RETURNING "AssignmentRevision" AS "Value"
                    """).ToArrayAsync(ct)).Single();
                while (accepted.TryDequeue(out var report))
                {
                    count++; gap = TimeSpan.FromTicks(Math.Max(gap.Ticks, (report.At - last).Ticks)); last = report.At;
                    lag = Math.Max(lag, current - report.Revision);
                }
                if (DateTimeOffset.UtcNow < nextHeartbeat) continue;
                nextHeartbeat += TimeSpan.FromSeconds(5);
                await f.HeartbeatAsync(node, ++sequence, Volatile.Read(ref generation));
                heartbeats++;
                var manifest = await db.NodeManifests.AsNoTracking().SingleAsync(x => x.NodeId == id, ct);
                var engine = await db.EngineNodes.AsNoTracking().SingleAsync(x => x.NodeId == id, ct);
                renewed += manifest.LastReadinessAt >= engine.LastHeartbeatAt ? 1 : 0;
            }
            gap = TimeSpan.FromTicks(Math.Max(gap.Ticks, (DateTimeOffset.UtcNow - last).Ticks));
            TestContext.Current.TestOutputHelper?.WriteLine($"{rate} change(s)/s for {seconds} s: {count} accepted reports, largest gap {gap}, "
                + $"largest revision lag {lag}, {renewed} of {heartbeats} heartbeats renewed");
            Assert.True(renewed > 0, $"no heartbeat renewed readiness at {rate}/s");
            Assert.True(gap <= TimeSpan.FromSeconds(30), $"gap {gap} at {rate}/s");
        }
        await stop.CancelAsync();
        await reader;
    }

    // A shard entry over the engine's entry bound can never be assigned: the placement fails instead of waiting for capacity.
    [Fact]
    public async Task An_oversize_shard_entry_is_a_placement_error()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        await f.RegisterSearchAsync();
        var build = await f.AcceptAsync();
        await using var db = f.Forge.Identity.SystemDb();
        await db.IndexArtifacts.IgnoreQueryFilters().Where(a => a.BuildId == build.TargetBuildId && a.Kind == IndexArtifactKind.Shard)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.StorageKey, new string('k', EngineLimits.MaxEntryBytes)), ct);
        var run = Assert.IsType<FleetRepositoryRun>(await f.ClaimAsync(build));
        var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
            await f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = run }, ct));
        Assert.Contains("assignment entry", error.Message);
        await f.CompleteAsync(run, failed: true);
        Assert.Empty(await db.DesiredPlacements.IgnoreQueryFilters().Where(p => p.RepositoryId == f.RepositoryId).ToArrayAsync(ct));
        var record = await db.RepositoryReconciliations.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.RepositoryId == f.RepositoryId, ct);
        Assert.Equal((ReconciliationOutcome.Failed, CompleteRepositoryReconciliationHandler.FailureCode), (record.Outcome, record.LastError));
    }

    // Gives the node the build's shards up to the given count, with SQL. The artifacts are analyzed before the placements are inserted, so
    // the placements' foreign-key checks are planned for thousands of artifacts instead of the fixture's two.
    private static async Task<FleetRepository> SeedAsync(ServingFixture f, RegisterNodeRequest node, int shards)
    {
        var ct = TestContext.Current.CancellationToken;
        var build = await f.AcceptAsync(); await f.ReconcileAsync(build);
        Assert.Equal(2, (await f.SnapshotAsync(node)).Search.Count);
        await using var db = f.Forge.Identity.SystemDb();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.artifacts SET "PartitionCount" = {shards} WHERE "BuildId" = {build.TargetBuildId} AND "Kind" = 1;
            INSERT INTO indexing.artifacts ("BuildId", "Kind", "Ordinal", "TenantId", "RepositoryId", "AttemptNumber", "ArtifactId",
                "PartitionCount", "ContentHash", "SizeBytes", "ResidentBytes", "FormatVersion", "StorageBackend", "StorageKey")
            SELECT "BuildId", "Kind", ordinal, "TenantId", "RepositoryId", "AttemptNumber", gen_random_uuid(),
                "PartitionCount", "ContentHash", "SizeBytes", "ResidentBytes", "FormatVersion", "StorageBackend", "StorageKey"
            FROM indexing.artifacts CROSS JOIN generate_series(2, {shards - 1}) AS ordinal
            WHERE "BuildId" = {build.TargetBuildId} AND "Kind" = 1 AND "Ordinal" = 0;
            ANALYZE indexing.artifacts;
            INSERT INTO serving.desired_placements ("NodeId", "TenantId", "RepositoryId", "BuildId", "Kind", "Ordinal", "AssignmentRevision")
            SELECT p."NodeId", p."TenantId", p."RepositoryId", p."BuildId", p."Kind", ordinal, p."AssignmentRevision"
            FROM serving.desired_placements p CROSS JOIN generate_series(2, {shards - 1}) AS ordinal
            WHERE p."NodeId" = {node.Node.NodeId} AND p."BuildId" = {build.TargetBuildId} AND p."Kind" = 1 AND p."Ordinal" = 0;
            ANALYZE serving.desired_placements;
            """, ct);
        return build;
    }
}
