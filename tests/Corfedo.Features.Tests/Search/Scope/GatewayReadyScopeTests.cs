using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Search.Scope;

[Trait("Category", "Integration")]
public sealed class GatewayReadyScopeTests
{
    // Real PostgreSQL holds 10,000 complete READY metadata fixtures with three replicas and 1,000 slots per node.
    // Warm admission/confirmation must keep every pin without database commands, share node copies and preserve fresh qualifications.
    // Synthetic accepted metadata proves routing bounds only; no Rust execution or artifact validation is claimed here.
    [Fact]
    public async Task Ten_thousand_ready_repositories_fit_with_three_replicas_and_zero_warm_commands()
    {
        var capture = new DatabaseCommandCapture();
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture);
        var ids = await SeedAsync(f, 10000, 1);
        var cold = await PrepareAsync(f);
        AssertRoutes(cold, ids);
        capture.Reset();
        var warm = await PrepareAsync(f);
        var confirmed = await f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = warm }, TestContext.Current.CancellationToken);
        AssertRoutes(confirmed, ids);
        Assert.False(confirmed.ScopeReduced);
        Assert.Empty(capture.Commands);
        Assert.All(capture.Commands, sql =>
        {
            Assert.Contains("Gateway compact authority", sql);
            Assert.DoesNotContain("indexing.artifacts", sql);
            Assert.DoesNotContain("serving.desired_placements", sql);
            Assert.DoesNotContain("serving.observed_placements", sql);
        });
        Assert.Equal(0, capture.TransactionStarts); Assert.Equal(0, capture.TransactionCommits); Assert.Equal(0, capture.TransactionRollbacks);
        var coldNodes = cold.Repositories.SelectMany(x => x.Replicas).GroupBy(x => x.Node.NodeId).ToDictionary(x => x.Key, x => x.First().Node);
        var warmNodes = confirmed.Repositories.SelectMany(x => x.Replicas).GroupBy(x => x.Node.NodeId).ToArray();
        Assert.Equal(30, warmNodes.Length);
        foreach (var group in warmNodes)
        {
            var node = group.First().Node;
            Assert.NotSame(coldNodes[group.Key], node);
            Assert.All(group, replica => Assert.Same(node, replica.Node));
        }
        using var budget = new ReadBudget(new() { Deadline = TimeSpan.FromMinutes(1), MaximumDeadline = TimeSpan.FromMinutes(1) }, null, null, default);
        var plan = SearchExecutionGroups.Create(confirmed, new(), budget, new TreeSearch(new() { MatchAll = new() }, new() { PageSize = 20 }));
        Assert.Empty(plan.UnavailableRepositories);
        Assert.Equal(ids, plan.Groups.SelectMany(x => x.Builds).Select(x => x.RepositoryId).Order());
        Assert.All(plan.Groups, group => Assert.Equal(3, group.EligibleReplicas(confirmed).Count));
    }

    // Sharing nodes cannot waive the per-request shard bound: complete two-shard builds at the same scope size must fail explicitly, not truncate replicas.
    [Fact]
    public async Task Shared_nodes_do_not_remove_the_prepared_shard_memory_limit()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        await SeedAsync(f, 10000, 2);
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => PrepareAsync(f));
        Assert.Equal(FailureCode.ResourceExhausted, failure.Code);
        Assert.Contains("snapshot exceeds its memory limit", failure.Message);
    }

    private static Task<PreparedCodeRead> PrepareAsync(ServingFixture f) =>
        f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead()).AsTask();

    private static void AssertRoutes(PreparedCodeRead read, long[] ids)
    {
        Assert.Equal(ids, read.Repositories.Select(x => x.RepositoryId));
        Assert.All(read.Repositories, route =>
        {
            Assert.NotNull(route.BuildId); Assert.True(route.IndexingEnabled); Assert.Equal(3, route.Replicas.Count);
            Assert.All(route.Replicas, replica => { var pin = Assert.Single(replica.Shards); Assert.Equal(0, pin.Ordinal); Assert.Equal(1, pin.PartitionCount); });
        });
    }

    private static async Task<long[]> SeedAsync(ServingFixture f, int count, int shards)
    {
        var nodes = new List<RegisterNodeRequest>();
        for (var i = 0; i < 30; i++)
        {
            var node = EngineControlFixture.Registration(NodeRole.Search); node.Node.NodeId = $"scope-{i:00}";
            Assert.Equal(LifecycleDecision.Accepted, (await f.Control.Destination.InvokeSystemAsync(new RegisterEngineNode
                { Caller = EngineControlFixture.Caller(node.Node, NodeRole.Search), Input = node })).Decision);
            nodes.Add(node);
        }
        await using var db = f.Forge.Identity.TenantDb();
        var worker = EngineControlFixture.Registration();
        await using (var system = f.Forge.Identity.SystemDb())
            worker.Node.Incarnation = EngineGuid.ToBytes((await system.EngineNodes.SingleAsync(x => x.NodeId == worker.Node.NodeId)).Incarnation);
        var ids = new List<long>(); var now = DateTimeOffset.UtcNow;
        // Bounded fixture batches keep setup memory finite.
        for (var offset = 0; offset < count; offset += 1000)
        {
            var repositories = Enumerable.Range(offset, Math.Min(1000, count - offset))
                .Select(i => CatalogTestData.NewRepository(f.Tenant, "ready-" + i)).ToArray();
            db.AddRange(repositories); await db.SaveAuthorityAsync();
            ids.AddRange(repositories.Select(x => x.RepositoryId)); db.ChangeTracker.Clear();
        }
        // The first repository has one complete build and three independently qualified copies on the first three nodes.
        var build = new IndexBuild { TenantId = f.Tenant, RepositoryId = ids[0], BuildId = Guid.NewGuid(), Generation = 1,
            ConfigurationRevision = 1, SettingsHash = new byte[32], WorkspaceInputsHash = new byte[32], PolicyHash = new byte[32], PolicyRevision = 1, ArtifactFormat = 1,
            OutputRevision = Corfedo.Features.Engine.EngineCompatibility.OutputRevision, PinnedCommit = new('a', 40),
            RequestIdempotencyKey = Guid.NewGuid(), RequestedBy = f.Forge.Identity.Actor, RequestedAt = now, CurrentAttemptNumber = 1,
            State = IndexBuildState.Accepted, AcceptedManifestHash = new byte[32], CommittedAt = new DateTimeOffset(2026, 10, 20, 12, 32, 5, TimeSpan.Zero) };
        db.Add(build);
        db.Add(new IndexBuildAttempt { TenantId = f.Tenant, RepositoryId = ids[0], BuildId = build.BuildId, AttemptNumber = 1,
            WorkerId = worker.Node.NodeId, WorkerIncarnation = EngineGuid.FromBytes(worker.Node.Incarnation),
            CreatedAt = now, AssignedAt = now, State = IndexAttemptState.Accepted, MaximumOutputBytes = 1024,
            CompletionId = Guid.NewGuid(), CompletionFingerprint = new byte[32], CompletionReceivedAt = now, CompletedAt = now,
            CompletionOutcomeKind = (int)CompleteBuildRequest.OutcomeOneofCase.Manifest, CompletionPayloadVersion = 1, CompletionPayload = [1] });
        for (var ordinal = 0; ordinal <= shards; ordinal++)
            db.Add(new IndexArtifact { TenantId = f.Tenant, RepositoryId = ids[0], BuildId = build.BuildId, AttemptNumber = 1,
                ArtifactId = Guid.NewGuid(), Kind = ordinal == shards ? IndexArtifactKind.BuildManifest : IndexArtifactKind.Shard,
                Ordinal = ordinal == shards ? 0 : ordinal, PartitionCount = ordinal == shards ? null : shards,
                ContentHash = new byte[32], SizeBytes = 1, FormatVersion = 1, StorageBackend = "shared", StorageKey = "metadata-fixture" });
        db.Add(new RepositoryPublication { TenantId = f.Tenant, RepositoryId = ids[0], TargetBuildId = build.BuildId, ServingBuildId = build.BuildId,
            ServingCommittedAt = build.CommittedAt });
        for (var replica = 0; replica < 3; replica++)
        for (var ordinal = 0; ordinal < shards; ordinal++)
        {
            db.Add(new DesiredPlacement { TenantId = f.Tenant, RepositoryId = ids[0], BuildId = build.BuildId,
                NodeId = nodes[replica].Node.NodeId, Kind = IndexArtifactKind.Shard, Ordinal = ordinal, AssignmentRevision = 1 });
            db.Add(new ObservedPlacement { TenantId = f.Tenant, RepositoryId = ids[0], BuildId = build.BuildId,
                NodeId = nodes[replica].Node.NodeId, NodeIncarnation = EngineGuid.FromBytes(nodes[replica].Node.Incarnation), Kind = IndexArtifactKind.Shard,
                Ordinal = ordinal, AssignmentRevision = 1, State = ObservedPlacementState.Ready, StateChangedAt = now });
        }
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        // Every further repository copies the first one's rows with its own identities; repository n uses nodes 3 * (n / 1000) to 3 * (n / 1000) + 2.
        await using (var system = f.Forge.Identity.SystemDb())
        foreach (var table in new[] { "indexing.builds", "indexing.build_attempts", "indexing.artifacts", "serving.repository_publications",
            "serving.desired_placements", "serving.observed_placements" })
        {
            // Table names are constants; identities and nodes are parameters. The record is built in LATERAL because `(function(...)).*`
            // evaluates the function once per column; generated columns are left to their defaults. ANALYZE gives the foreign-key checks of the next table statistics for the copied rows.
            var sql = $$"""
                INSERT INTO {{table}} ({{await TableColumns.WritableAsync(system, table)}})
                SELECT {{await TableColumns.WritableAsync(system, table, "copied")}}
                FROM (SELECT to_jsonb(t) AS row FROM {{table}} t WHERE t."RepositoryId" = {0}) source,
                    unnest({1}::bigint[]) WITH ORDINALITY target(id, position),
                    LATERAL (SELECT ((position - 1) / 1000 * 3 + array_position({2}::text[], source.row->>'NodeId'))::int AS node) placement,
                    LATERAL jsonb_populate_record(NULL::{{table}}, source.row || jsonb_strip_nulls(jsonb_build_object(
                        'RepositoryId', target.id,
                        'BuildId', md5((source.row->>'BuildId') || target.id)::uuid,
                        'TargetBuildId', md5((source.row->>'TargetBuildId') || target.id)::uuid,
                        'ServingBuildId', md5((source.row->>'ServingBuildId') || target.id)::uuid,
                        'ArtifactId', md5((source.row->>'ArtifactId') || target.id)::uuid,
                        'RequestIdempotencyKey', md5((source.row->>'RequestIdempotencyKey') || target.id)::uuid,
                        'NodeId', ({2}::text[])[placement.node],
                        'NodeIncarnation', ({3}::uuid[])[placement.node]))) copied
                WHERE target.position > 1;
                ANALYZE {{table}};
                """;
            await system.Database.ExecuteSqlRawAsync(sql, [ids[0], ids.ToArray(), nodes.Select(x => x.Node.NodeId).ToArray(),
                nodes.Select(x => EngineGuid.FromBytes(x.Node.Incarnation)).ToArray()]);
        }
        // The fixture's original unindexed repository is not part of this exact READY scope.
        await db.Repositories.Where(x => x.RepositoryId == f.RepositoryId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Lifecycle, Corfedo.Data.Entities.Catalog.RepositoryLifecycle.Deleted));
        await CatalogTestData.RecordChangeAsync(db, f.Tenant, f.RepositoryId);
        await using (var system = f.Forge.Identity.SystemDb())
        {
            var readyAt = await system.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
            await system.EngineNodes.Where(x => x.NodeId.StartsWith("scope-")).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastHeartbeatAt, readyAt));
            foreach (var node in nodes)
                await system.NodeManifests.Where(x => x.NodeId == node.Node.NodeId).ExecuteUpdateAsync(u =>
                    u.SetProperty(x => x.ReadinessIncarnation, EngineGuid.FromBytes(node.Node.Incarnation)).SetProperty(x => x.ReadinessRevision, x => x.Revision).SetProperty(x => x.LastReadinessAt, readyAt));
        }
        Assert.All(await db.DesiredPlacements.GroupBy(x => x.NodeId).Select(x => x.Count()).ToArrayAsync(), slots => Assert.InRange(slots, 1, 4096));
        var state = await db.TenantRoutingStates.SingleOrDefaultAsync();
        if (state is null) db.TenantRoutingStates.Add(state = new() { TenantId = f.Tenant });
        state.Revision++;
        Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.Routing, f.Tenant, (string?)null, state.Revision);
        await db.SaveChangesAsync();
        await f.SweepAsync();
        await f.Forge.WaitForReadStateAsync();
        return ids.Order().ToArray();
    }
}
