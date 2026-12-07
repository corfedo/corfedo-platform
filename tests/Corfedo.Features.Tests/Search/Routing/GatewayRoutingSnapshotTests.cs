using Corfedo.Features.Search.State;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Processes;
using Corfedo.Data.DesignTime;
using Microsoft.Extensions.Logging.Abstractions;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Postgres;
using System.Data.Common;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Search.Routing;

[Trait("Category", "Integration")]
public sealed class GatewayRoutingSnapshotTests(ITestOutputHelper output)
{
    // Oversized strict scopes, contradictory address/selector shapes and invalid revisions fail before database work, never by materializing a truncated request.
    [Fact]
    public async Task Invalid_scope_shapes_are_rejected_before_authority_reads()
    {
        var capture = new DatabaseCommandCapture(); await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture);
        var invalid = new PrepareCodeRead[]
        {
            new() { RepositoryIds = Enumerable.Range(1, 10001).Select(x => (long)x).ToArray() },
            new() { RepositoryIds = [f.RepositoryId], Selectors = [] },
            new() { RepositoryIds = [f.RepositoryId], Address = new() { Repository = "example.test/repository" } },
            new() { Selectors = [], Address = new() { Repository = "example.test/repository" } },
            new() { Address = new() { Repository = "example.test/repository", Revision = "abc1234-" } },
            new() { Address = new() { Repository = "example.test/repository", Revision = "abc12" } }
        };
        capture.Reset();
        foreach (var request in invalid)
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
                f.Forge.GatewayReads.PrepareAsync(request, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(capture.Commands); Assert.Equal(0, capture.TransactionStarts);
    }

    // Complete implicit scopes retain unindexed members; warm preparation plus strict access confirmation uses no SQL commands at either scope size.
    [Theory]
    [InlineData(1)] [InlineData(10000)]
    public async Task Warm_application_preparation_and_access_confirmation_have_constant_command_count(int count)
    {
        var capture = new DatabaseCommandCapture();
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            db.AddRange(Enumerable.Range(1, count - 1).Select(i =>
            { var row = CatalogTestData.NewRepository(f.Tenant, "extra" + i); row.IndexingEnabled = false; return row; }));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await f.Forge.WaitForFeedAsync();
        // Fixture setup lists repositories through the Gateway; the measured preparation starts without a tenant authorization.
        await f.Forge.GatewayServices.GetRequiredService<Corfedo.Runtime.Snapshots.SnapshotStore<Guid, TenantAuthorization>>().ReloadAsync(TestContext.Current.CancellationToken);
        capture.Reset();
        var cold = await PrepareAsync(f, TestContext.Current.CancellationToken);
        Assert.Equal(count, cold.Repositories.Count); Assert.All(cold.Repositories, x => Assert.Null(x.BuildId));
        Assert.Equal(count - 1, cold.Repositories.Count(x => !x.IndexingEnabled));
        Assert.Equal(1, capture.TransactionStarts); Assert.Equal(1, capture.TransactionCommits);
        Assert.Contains(capture.Commands, x => x.Contains("Tenant authorization repositories", StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Commands, x => x.Contains("Gateway routing publications", StringComparison.Ordinal));
        capture.Reset();
        var warm = await PrepareAsync(f, TestContext.Current.CancellationToken);
        Assert.Equal(cold.Repositories.Select(x => x.RepositoryId), warm.Repositories.Select(x => x.RepositoryId));
        var confirmed = await f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = warm }, TestContext.Current.CancellationToken);
        Assert.Equal(warm.Repositories.Select(x => x.RepositoryId), confirmed.Repositories.Select(x => x.RepositoryId));
        Assert.False(confirmed.ScopeReduced); Assert.Equal(warm.ExpiresAt, confirmed.ExpiresAt);
        AssertCompact(capture, 0);
    }

    // Exact READY shape survives expired readiness in a cold capture; full reports and ordinary heartbeat renewal restore both replicas without artifact reads or a sweep.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Expired_routes_recover_on_unchanged_full_reports_without_structural_rebuild(bool captureWhileExpired)
    {
        var capture = new DatabaseCommandCapture();
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture);
        await using (var db = f.Forge.Identity.SystemDb())
        { var policy = await db.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); policy.ReplicaCount = 2; policy.Revision++; await db.SaveAuthorityAsync(); }
        var nodes = new[] { await f.RegisterSearchAsync(), await f.RegisterSearchAsync("dev-search-2") };
        var build = await f.AcceptAsync(); await f.ReconcileAsync(build);
        foreach (var node in nodes) await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        foreach (var node in nodes) await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        await AwaitReplicas(f, 2);
        if (!captureWhileExpired) Assert.Equal(2, Assert.Single((await PrepareAsync(f, TestContext.Current.CancellationToken)).Repositories).Replicas.Count);
        // Age the entire committed report consistently. Heartbeats stay fresh: recovery from an expired heartbeat advances Control authority separately.
        await using (var db = f.Forge.Identity.SystemDb())
        {
            await db.NodeManifests.Where(x => x.NodeId.StartsWith("dev-search")).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastReadinessAt, DateTimeOffset.UtcNow.AddMinutes(-1)), cancellationToken: TestContext.Current.CancellationToken);
        }
        await f.SweepAsync();
        await AwaitReplicas(f, 0);
        capture.Reset();
        var expired = Assert.Single((await PrepareAsync(f, TestContext.Current.CancellationToken)).Repositories);
        Assert.Equal(build.TargetBuildId, expired.BuildId); Assert.Empty(expired.Replicas);
        if (!captureWhileExpired) AssertCompact(capture, 0);
        foreach (var node in nodes)
        {
            await f.Control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, f.Headers(node.Node.NodeId), cancellationToken: TestContext.Current.CancellationToken);
            await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        }
        await AwaitReplicas(f, 2);
        capture.Reset();
        var renewed = Assert.Single((await PrepareAsync(f, TestContext.Current.CancellationToken)).Repositories);
        Assert.Equal(build.TargetBuildId, renewed.BuildId); Assert.Equal(2, renewed.Replicas.Count);
        Assert.All(renewed.Replicas, x => Assert.Equal(2, x.Shards.Count)); AssertCompact(capture, 0);
        // Revoking one node without a hint excludes just that replica once Control assesses it.
        await using (var db = f.Forge.Identity.SystemDb())
            await db.EngineNodes.Where(x => x.NodeId == nodes[0].Node.NodeId).ExecuteUpdateAsync(u =>
                u.SetProperty(x => x.RevokedBefore, DateTimeOffset.UtcNow.AddSeconds(1)), cancellationToken: TestContext.Current.CancellationToken);
        await f.SweepAsync();
        await AwaitReplicas(f, 1);
        capture.Reset();
        Assert.Equal(nodes[1].Node.NodeId, Assert.Single(Assert.Single((await PrepareAsync(f, TestContext.Current.CancellationToken)).Repositories).Replicas).Node.NodeId);
        AssertCompact(capture, 0);
    }

    // A failed refresh retries on its own: the feed applies no further rows unless routing changes again.
    [Fact]
    public async Task Failed_routing_refresh_retries_without_another_change()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        var fault = new FailOnce("Gateway routing publications");
        await using var replica = new RoutingReplica(f, new(), fault);
        await replica.StartAsync();
        await Eventual.UntilAsync(() => Task.FromResult(replica.Clock.IsReady && replica.Routes.Capture(f.Tenant).Repositories.ContainsKey(f.RepositoryId)),
            "startup routes");
        fault.Armed = true;
        await using (var db = f.Forge.Identity.SystemDb())
        {
            ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.Routing, f.Tenant, (string?)null, 1);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await Eventual.UntilAsync(() => Task.FromResult(fault.Failed), "a failed refresh");
        await Eventual.UntilAsync(() =>
        {
            try { return Task.FromResult(replica.Routes.Capture(f.Tenant).Repositories.ContainsKey(f.RepositoryId)); }
            catch (OperationFailure) { return Task.FromResult(false); }
        }, "recovered routing");
    }

    // Startup remains unready while coherent routing is loading; subsequent reads only project the installed value.
    [Fact]
    public async Task Startup_waits_for_routing_and_loaded_replicas_need_no_request_queries()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync();
        var build = await f.AcceptAsync(shardCount: 257);
        await f.ReconcileAsync(build);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        using var barrier = new RoutingPageBarrier();
        var capture = new DatabaseCommandCapture();
        await using var replica = new RoutingReplica(f, new(), barrier, capture);
        await replica.StartAsync();
        await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(replica.Clock.IsReady);
        barrier.Continue.TrySetResult();
        await Eventual.UntilAsync(() => Task.FromResult(replica.Clock.IsReady), "startup routing load");
        // The initial feed can also schedule a background reload. Measure startup's capture separately.
        await replica.Routes.StopAsync(CancellationToken.None);
        var startupContext = capture.ContextCommands.First(x => x.Sql.Contains("Gateway routing artifacts", StringComparison.Ordinal)).ContextId;
        var startupCommands = capture.ContextCommands.Where(x => x.ContextId == startupContext).Select(x => x.Sql).ToArray();
        var route = replica.Routes.Capture(f.Tenant).Repositories[f.RepositoryId];
        var pins = Assert.Single(route.Serving!.Replicas).Shards;
        Assert.Equal(Enumerable.Range(0, 257), pins.Select(x => x.Ordinal));
        Assert.Equal(2, startupCommands.Count(x => x.Contains("Gateway routing artifacts", StringComparison.Ordinal)));
        Assert.Equal(2, startupCommands.Count(x => x.Contains("Gateway routing placements", StringComparison.Ordinal)));
        capture.Reset();
        Assert.Same(route, replica.Routes.Capture(f.Tenant).Repositories[f.RepositoryId]);
        Assert.Empty(capture.Commands);
    }

    // Repository feed rows schedule a narrow background capture on every replica, while the installed view remains readable.
    [Fact]
    public async Task Repository_reload_is_narrow_nonblocking_and_reaches_two_replicas()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            db.AddRange(Enumerable.Range(1, 1000).Select(i => CatalogTestData.NewRepository(f.Tenant, "extra" + i)));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var capture = new DatabaseCommandCapture();
        using var barrier = new RoutingPageBarrier();
        await using var first = new RoutingReplica(f, new(), barrier, capture);
        await using var second = new RoutingReplica(f, new());
        await first.StartAsync();
        await second.StartAsync();
        await Eventual.UntilAsync(() => Task.FromResult(first.Clock.IsReady && second.Clock.IsReady), "empty startup");
        var old = first.Routes.Capture(f.Tenant);
        var node = await f.RegisterSearchAsync();
        var build = await f.AcceptAsync();
        await f.ReconcileAsync(build);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(first.Clock.IsFresh);
        var whileLoading = first.Routes.Capture(f.Tenant);
        Assert.Empty(whileLoading.Repositories);
        barrier.Continue.TrySetResult();
        await Eventual.UntilAsync(() => Task.FromResult(Ready(first) && Ready(second)), "published routes on both replicas");
        Assert.Empty(old.Repositories);
        var queries = capture.Commands.Where(x => x.Contains("Gateway routing publications", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(queries);
        Assert.All(queries, sql => Assert.Contains("\"RepositoryId\" =", sql, StringComparison.Ordinal));
        Assert.Single(first.Routes.Capture(f.Tenant).Repositories);

        await using (var db = f.Forge.Identity.SystemDb())
        {
            var policy = await db.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            policy.RetentionSeconds = 400;
            policy.Revision++;
            await db.SaveAuthorityAsync();
        }
        await Eventual.UntilAsync(() => Task.FromResult(new[] { first, second }.All(replica =>
            replica.Routes.Capture(f.Tenant).RetentionSeconds == 400)), "policy reload on both replicas");
        long revision;
        await using (var db = f.Forge.Identity.SystemDb())
        {
            var draining = await db.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, cancellationToken: TestContext.Current.CancellationToken);
            draining.State = EngineNodeState.Draining;
            revision = ++draining.AuthorityRevision;
            await db.SaveAuthorityAsync();
        }
        await Eventual.UntilAsync(() => Task.FromResult(new[] { first, second }.All(replica =>
            replica.Nodes.Nodes[node.Node.NodeId].State == EngineNodeState.Draining
            && replica.Routes.Capture(f.Tenant).Nodes[node.Node.NodeId].AuthorityRevision == revision)),
            "node qualification and placement reload on both replicas");

        bool Ready(RoutingReplica replica) => replica.Routes.Capture(f.Tenant).Repositories
            .TryGetValue(f.RepositoryId, out var route) && route.Serving?.BuildId == build.TargetBuildId && route.Serving.Replicas.Count == 1;
    }

    // A node change recaptures all of a tenant's repositories on that node in one transaction, with the node's placement bound at most.
    [Theory]
    [InlineData(1)][InlineData(100)][InlineData(4096)]
    public async Task Node_change_recaptures_each_tenant_in_one_transaction(int repositories)
    {
        // Fleet work runs only when the test claims it, so no other routing change overlaps the measured recapture.
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        await CopyPublishedRepositoryAsync(f, repositories - 1);
        var capture = new DatabaseCommandCapture();
        await using var replica = new RoutingReplica(f, new(), capture);
        await replica.StartAsync();
        await Eventual.UntilAsync(() => Task.FromResult(Routed(-1)), "startup routes");
        var contexts = new ReadContextFactory(ProductDatabaseOptions.Create(f.Forge.Identity.Database.ConnectionString));
        var ids = replica.Routes.Capture(f.Tenant).Repositories.Keys.Order().ToArray();
        var direct = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(repositories, (await TenantRoutingCapture.ReadAsync(contexts, f.Tenant, ids, new(), TestContext.Current.CancellationToken)).Repositories.Count);
        direct.Stop();
        // The first feed tick replays changes that committed after the oldest transaction open in the cluster at startup, which
        // includes this test's own setup while another test holds a transaction; their recapture finishes before the measurement.
        await Eventual.UntilAsync(() => Task.FromResult(replica.Clock.IsReady && replica.Routes.Settled), "startup feed tick applied");

        capture.Reset();
        long revision;
        var started = System.Diagnostics.Stopwatch.StartNew();
        await using (var db = f.Forge.Identity.SystemDb())
        {
            var changed = await db.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, TestContext.Current.CancellationToken);
            revision = ++changed.AuthorityRevision;
            await db.SaveAuthorityAsync();
        }
        await Eventual.UntilAsync(() => Task.FromResult(Routed(revision)), "recaptured routes");
        started.Stop();
        Assert.Equal(1, capture.TransactionStarts); Assert.Equal(1, capture.TransactionCommits);
        output.WriteLine($"Recapture of {repositories} repositories on one node: capture {direct.ElapsedMilliseconds} ms, "
            + $"commit to installed routes {started.ElapsedMilliseconds} ms (feed poll 100 ms).");

        bool Routed(long authority)
        {
            var view = replica.Routes.Capture(f.Tenant);
            return view.Repositories.Count == repositories && view.Nodes.TryGetValue(node.Node.NodeId, out var captured)
                && (authority < 0 || captured.AuthorityRevision == authority)
                && view.Repositories.Values.All(route => route.Serving?.Replicas.Count == 1);
        }
    }

    // Copies the published fixture repository's catalogue, build, artifact, publication and placement rows under new identities.
    private static async Task CopyPublishedRepositoryAsync(ServingFixture f, int copies)
    {
        await using var db = f.Forge.Identity.SystemDb();
        foreach (var table in new[] { "catalog.repositories", "indexing.builds", "indexing.build_attempts", "indexing.artifacts",
            "serving.repository_publications", "serving.desired_placements", "serving.observed_placements" })
        {
            // Table names are constants; the source repository and copy count are parameters. The record is built in LATERAL
            // because `(function(...)).*` evaluates the function once per column. ANALYZE gives the foreign-key checks of the
            // next table statistics for the copied rows instead of the fixture's few. Generated columns are left to their defaults.
            var sql = $$"""
                INSERT INTO {{table}} ({{await TableColumns.WritableAsync(db, table)}}) OVERRIDING SYSTEM VALUE
                SELECT {{await TableColumns.WritableAsync(db, table, "copied")}}
                FROM (SELECT to_jsonb(t) AS row FROM {{table}} t WHERE t."RepositoryId" = {0}) source, generate_series(1, {1}) copy,
                    LATERAL jsonb_populate_record(NULL::{{table}}, source.row || jsonb_strip_nulls(jsonb_build_object(
                    'RepositoryId', 1000000 + copy,
                    'ExternalRepositoryId', (source.row->>'ExternalRepositoryId') || '-' || copy,
                    'CurrentName', (source.row->>'CurrentName') || '-' || copy,
                    'BuildId', md5((source.row->>'BuildId') || copy)::uuid,
                    'ServingBuildId', md5((source.row->>'ServingBuildId') || copy)::uuid,
                    'TargetBuildId', md5((source.row->>'TargetBuildId') || copy)::uuid,
                    'RetainedBuildId', md5((source.row->>'RetainedBuildId') || copy)::uuid,
                    'ArtifactId', md5((source.row->>'ArtifactId') || copy)::uuid,
                    'RequestIdempotencyKey', md5((source.row->>'RequestIdempotencyKey') || copy)::uuid))) copied;
                ANALYZE {{table}};
                """;
            await db.Database.ExecuteSqlRawAsync(sql, [f.RepositoryId, copies], TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Every_node_state_and_routability_value_reaches_both_replicas_exactly()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var registered = await f.RegisterSearchAsync();
        var id = registered.Node.NodeId;
        await using var first = new RoutingReplica(f, new());
        await using var second = new RoutingReplica(f, new());
        await first.StartAsync();
        await second.StartAsync();
        foreach (var state in Enum.GetValues<EngineNodeState>())
        foreach (var routable in new[] { false, true })
        {
            long revision;
            await using (var db = f.Forge.Identity.SystemDb())
            {
                var node = await db.EngineNodes.SingleAsync(x => x.NodeId == id, cancellationToken: TestContext.Current.CancellationToken);
                node.State = state;
                node.Routable = routable;
                revision = ++node.AuthorityRevision;
                await db.SaveAuthorityAsync();
            }
            await Eventual.UntilAsync(() => Task.FromResult(new[] { first, second }.All(replica =>
                replica.Nodes.Nodes.TryGetValue(id, out var node) && node.AuthorityRevision == revision)),
                "node revision on both feed replicas");
            foreach (var replica in new[] { first, second })
            {
                Assert.Equal(state, replica.Nodes.Nodes[id].State);
                Assert.Equal(routable, replica.Nodes.Nodes[id].Routable);
            }
        }
    }

    // An oversized capture publishes no partial replica and keeps startup unready.
    [Fact]
    public async Task Memory_refusal_never_publishes_a_partial_replica()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync();
        var build = await f.AcceptAsync(shardCount: 1025);
        await f.ReconcileAsync(build);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        var contexts = new ReadContextFactory(ProductDatabaseOptions.Create(f.Forge.Identity.Database.ConnectionString));
        var store = new RoutingStore(contexts, new() { MaximumBytes = 1024 * 1024 }, NullLogger<RoutingStore>.Instance);
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => store.ReloadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.ResourceExhausted, failure.Code);
        Assert.Empty(store.Capture(f.Tenant).Repositories);
    }

    // The capture reads each node's supported protocol versions into its routed replica, and a confirmation's refreshed route keeps it:
    // a node listing version 2 serves the module ranking rounds, a node listing only version 1 does not, so a read over both runs in one wave.
    [Fact]
    public async Task Routed_replicas_carry_the_ranking_rounds_capability()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        await using (var db = f.Forge.Identity.SystemDb())
        { var policy = await db.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); policy.ReplicaCount = 2; policy.Revision++; await db.SaveAuthorityAsync(); }
        var nodes = new[] { await f.RegisterSearchAsync(), await f.RegisterSearchAsync("dev-search-2", protocolVersions: [1, 2]) };
        var build = await f.AcceptAsync(); await f.ReconcileAsync(build);
        foreach (var node in nodes) await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        foreach (var node in nodes) await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        await AwaitReplicas(f, 2);
        var read = await PrepareAsync(f, TestContext.Current.CancellationToken);
        var confirmed = await f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = read }, TestContext.Current.CancellationToken);
        foreach (var current in new[] { read, confirmed })
            Assert.Equal([("dev-search", false), ("dev-search-2", true)],
                Assert.Single(current.Repositories).Replicas.Select(x => (x.Node.NodeId, x.Node.ServesRankingRounds)).OrderBy(x => x.NodeId, StringComparer.Ordinal));
        using var budget = new ReadBudget(new() { Deadline = TimeSpan.FromMinutes(1), MaximumDeadline = TimeSpan.FromMinutes(1) }, null, null, TestContext.Current.CancellationToken);
        Assert.False(SearchExecutionGroups.Create(read, new(), budget, new TreeSearch(new() { MatchAll = new() }, new() { PageSize = 20, SnippetBytes = 512 })).RoundsMode);
    }

    private static Task<PreparedCodeRead> PrepareAsync(ServingFixture f, CancellationToken ct = default) =>
        f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), ct).AsTask();

    private static Task AwaitReplicas(ServingFixture f, int count) => Eventual.UntilAsync(async () =>
        (await PrepareAsync(f)).Repositories.Single().Replicas.Count == count, "routing replica count");

    private sealed class RoutingReplica : IAsyncDisposable
    {
        public RoutingStore Routes { get; }
        public NodeStore Nodes { get; }
        public ChangeFeedClock Clock { get; }
        private readonly PostgresSignals _signals;
        private readonly ChangeFeedListener _listener;
        public RoutingReplica(ServingFixture fixture, RoutingStoreOptions options, params IInterceptor[] interceptors)
        {
            var connection = fixture.Forge.Identity.Database.ConnectionString;
            var contexts = new ReadContextFactory(new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(connection)).AddInterceptors(interceptors).Options);
            Routes = new(contexts, options, NullLogger<RoutingStore>.Instance);
            Nodes = new(contexts, new(), NullLogger<NodeStore>.Instance);
            var feed = new ChangeFeedOptions { PollInterval = TimeSpan.FromMilliseconds(100) };
            Clock = new(feed, TimeProvider.System);
            _signals = new(connection);
            _listener = new(new(connection), feed, Clock, _signals.Signals, [Routes, Nodes], TimeProvider.System, NullLogger<ChangeFeedListener>.Instance);
        }
        public async Task StartAsync()
        {
            await Routes.StartAsync(default);
            await Nodes.StartAsync(default);
            await _listener.StartAsync(default);
        }
        public async ValueTask DisposeAsync()
        {
            await _listener.StopAsync(default);
            await Nodes.StopAsync(default);
            await Routes.StopAsync(default);
            _listener.Dispose();
            Routes.Dispose();
            await _signals.DisposeAsync();
        }
    }

    private static void AssertCompact(DatabaseCommandCapture capture, int count)
    {
        Assert.Equal(count, capture.Commands.Count);
        Assert.All(capture.Commands, sql =>
        {
            Assert.Contains("Gateway compact authority", sql, StringComparison.Ordinal);
            foreach (var table in new[] { "catalog.repositories", "indexing.artifacts", "serving.desired_placements", "serving.observed_placements", "secrets." })
                Assert.DoesNotContain(table, sql, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(0, capture.TransactionStarts); Assert.Equal(0, capture.TransactionCommits); Assert.Equal(0, capture.TransactionRollbacks);
    }

    // Fails the first matching command after it is armed.
    private sealed class FailOnce(string tag) : DbCommandInterceptor
    {
        private int _failed;
        public volatile bool Armed;
        public bool Failed => Volatile.Read(ref _failed) == 1;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains(tag, StringComparison.Ordinal) && Interlocked.Exchange(ref _failed, 1) == 0)
                throw new InvalidOperationException("Injected routing read failure.");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class RoutingPageBarrier : DbCommandInterceptor, IDisposable
    {
        private int _used;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData data,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("Gateway routing publications", StringComparison.Ordinal) && Interlocked.Exchange(ref _used, 1) == 0)
            { Entered.TrySetResult(); await Continue.Task.WaitAsync(cancellationToken); }
            return result;
        }
        public void Dispose() => Continue.TrySetResult();
    }
}
