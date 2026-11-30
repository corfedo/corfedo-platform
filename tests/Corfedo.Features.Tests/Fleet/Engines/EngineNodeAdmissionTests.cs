using System.Diagnostics;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Health;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Search.Reads;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Transport;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Engines;

// In the indexing admission collection: the clone-minting test's single claim must pass the process-wide claim gate to reach the forge call.
[Collection("Indexing admission")]
[Trait("Category", "Integration")]
public sealed class EngineNodeAdmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A node ID is admitted by its first registration, which creates the row and is audited once; later registrations of the same or a new
    // incarnation add no admission.
    [Fact]
    public async Task First_registration_admits_the_node_once()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var node = EngineControlFixture.Registration(NodeRole.Search);
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(node, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(node, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
        var replacement = node.Clone(); replacement.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(replacement, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
        await using var db = f.Identity.SystemDb();
        var row = await db.EngineNodes.SingleAsync(Ct);
        Assert.Equal(EngineNodeRole.Search, row.Role); Assert.Null(row.RevokedBefore);
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "engine.node.admit").ToArrayAsync(Ct));
        var status = await f.StatusAsync(node.Node.NodeId);
        Assert.True(status.Admitted); Assert.Equal(EngineGuid.FromBytes(replacement.Node.Incarnation), status.Incarnation);
    }

    // A revocation refuses the old certificate at the next handler: an open watch ends within one tick, and heartbeat, registration and claims
    // fail. The node is unroutable at once.
    [Fact]
    public async Task Revocation_refuses_the_old_certificate_on_every_call()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations);
        var search = EngineControlFixture.Registration(NodeRole.Search); var indexer = EngineControlFixture.Registration();
        await f.Client.RegisterNodeAsync(search, f.Headers(NodeRole.Search), cancellationToken: Ct);
        await f.Client.RegisterNodeAsync(indexer, f.Headers(), cancellationToken: Ct);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var watch = new EngineFleet.EngineFleetClient(f.Channel).WatchAssignments(new() { Node = search.Node }, f.Headers(NodeRole.Search), cancellationToken: timeout.Token);
        Assert.True(await watch.ResponseStream.MoveNext(timeout.Token));
        var waiting = watch.ResponseStream.MoveNext(timeout.Token);
        var revoked = await f.RevokeAsync(search.Node.NodeId); await f.RevokeAsync(indexer.Node.NodeId);
        Assert.False(revoked.Admitted); Assert.NotNull(revoked.RevokedBefore);
        var clock = Stopwatch.StartNew();
        await Unauthenticated(() => waiting);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"The watch ended after {clock.Elapsed}.");
        await Unauthenticated(() => f.Client.HeartbeatAsync(new() { Node = search.Node, Sequence = 1 }, f.Headers(NodeRole.Search)).ResponseAsync);
        await Unauthenticated(() => f.Client.RegisterNodeAsync(search, f.Headers(NodeRole.Search)).ResponseAsync);
        var replacement = search.Clone(); replacement.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        await Unauthenticated(() => f.Client.RegisterNodeAsync(replacement, f.Headers(NodeRole.Search)).ResponseAsync);
        await Unauthenticated(() => new BuildCoordinator.BuildCoordinatorClient(f.Channel).ClaimBuildsAsync(new() { Node = indexer.Node, AvailableSlots = 1 }, f.Headers()).ResponseAsync);
        await using var db = f.Identity.SystemDb();
        Assert.False((await db.EngineNodes.SingleAsync(x => x.NodeId == search.Node.NodeId, Ct)).Routable);
        Assert.Equal(2, await db.AuditEvents.CountAsync(x => x.Action == "engine.node.revoke", Ct));
    }

    // A certificate issued after the revocation brings the same process back without a restart: its unchanged registration is admitted again
    // as a new registration, which needs fresh readiness, and its heartbeats are accepted. The old certificate stays refused.
    [Fact]
    public async Task Certificate_issued_after_revocation_readmits_the_same_incarnation()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var node = EngineControlFixture.Registration(NodeRole.Search);
        var old = f.Nodes.Issue(node.Node.NodeId, NodeRole.Search); f.Nodes.Use(node.Node.NodeId, NodeRole.Search, old);
        await f.Client.RegisterNodeAsync(node, f.Headers(NodeRole.Search), cancellationToken: Ct);
        EngineNode before;
        await using (var db = f.Identity.SystemDb()) before = await db.EngineNodes.AsNoTracking().SingleAsync(Ct);
        var revoked = await f.RevokeAsync(node.Node.NodeId);
        f.Nodes.Use(node.Node.NodeId, NodeRole.Search, IssueAfter(f, node.Node.NodeId, NodeRole.Search, revoked.RevokedBefore!.Value));
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(node, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
        await using (var db = f.Identity.SystemDb())
        {
            var after = await db.EngineNodes.AsNoTracking().SingleAsync(Ct);
            Assert.Equal(before.Incarnation, after.Incarnation); Assert.True(after.RegisteredAt >= revoked.RevokedBefore);
            Assert.False(after.Routable); Assert.Single(await db.EngineIncarnations.ToArrayAsync(Ct));
        }
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
        Assert.True((await f.StatusAsync(node.Node.NodeId)).Admitted);
        f.Nodes.Use(node.Node.NodeId, NodeRole.Search, old);
        await Unauthenticated(() => f.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 2 }, f.Headers(NodeRole.Search)).ResponseAsync);
    }

    // A renewed certificate on a new connection continues the registered process: watch, heartbeat and a registration replay are accepted
    // without a new registration.
    [Fact]
    public async Task Renewed_certificate_takes_over_without_a_failed_call()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var node = EngineControlFixture.Registration(NodeRole.Search);
        await f.Client.RegisterNodeAsync(node, f.Headers(NodeRole.Search), cancellationToken: Ct);
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
        f.Nodes.Use(node.Node.NodeId, NodeRole.Search, f.Nodes.Issue(node.Node.NodeId, NodeRole.Search, notAfter: DateTimeOffset.UtcNow.AddHours(24)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var watch = new EngineFleet.EngineFleetClient(f.Channel).WatchAssignments(new() { Node = node.Node }, f.Headers(NodeRole.Search), cancellationToken: timeout.Token);
        Assert.True(await watch.ResponseStream.MoveNext(timeout.Token));
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 2 }, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(node, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
        await using var db = f.Identity.SystemDb(); var row = await db.EngineNodes.SingleAsync(Ct);
        Assert.Equal(1, row.AuthorityRevision); Assert.Equal(2UL, row.HeartbeatSequence);
    }

    // The engine listener keeps the intermediates a node sent in the handshake with its certificate, so the connection's check after a CA bundle
    // change still chains: an open watch and later calls on the connection continue.
    [Fact]
    public async Task Intermediate_issued_certificate_survives_a_trust_change()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var node = EngineControlFixture.Registration(NodeRole.Search);
        using var certificates = new TestCertificates(); using var other = new TestCertificates(freshAuthority: true);
        using var intermediate = certificates.IssueIntermediate();
        f.Nodes.Use(node.Node.NodeId, NodeRole.Search, certificates.IssueEngine("search", node.Node.NodeId, issuer: intermediate), intermediate);
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(node, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var watch = new EngineFleet.EngineFleetClient(f.Channel).WatchAssignments(new() { Node = node.Node }, f.Headers(NodeRole.Search), cancellationToken: timeout.Token);
        Assert.True(await watch.ResponseStream.MoveNext(timeout.Token));
        var waiting = watch.ResponseStream.MoveNext(timeout.Token);
        f.AddAuthority(other.Root);
        // Two ticks of the watch re-check the connection's certificate under the new generation.
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        Assert.False(waiting.IsCompleted, waiting.IsFaulted ? waiting.Exception!.InnerException!.Message : "The watch ended.");
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, f.Headers(NodeRole.Search), cancellationToken: Ct)).Decision);
    }

    // A revoked worker during the external forge call must receive no assignment; its committed reservation remains recoverable
    // and neither upload authority nor a second capacity charge may be created.
    [Fact]
    public async Task Revocation_during_clone_minting_fences_assignment()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await forge.CreateBuildRequestAsync();
        await forge.Gateway(false).InvokeAsync(request, forge.Identity.Authority, Ct);
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles);
        var node = EngineControlFixture.Registration(); await f.Client.RegisterNodeAsync(node, f.Headers(), cancellationToken: Ct);
        // The provider endpoint turns a hook failure into a forge error, which the claim defers; await the revocation to surface it.
        Task? revocation = null;
        forge.DuringProviderCall = () => {
            forge.DuringProviderCall = null;
            var pending = f.RevokeAsync(node.Node.NodeId);
            revocation = pending;
            return pending;
        };
        var claim = new BuildCoordinator.BuildCoordinatorClient(f.Channel).ClaimBuildsAsync(new() {
            Node = node.Node, AvailableSlots = 1 }, f.Headers(), cancellationToken: Ct).ResponseAsync;
        var claimed = await Record.ExceptionAsync(() => claim);
        Assert.NotNull(revocation); await revocation;
        Assert.Equal(StatusCode.Unauthenticated, Assert.IsType<RpcException>(claimed).StatusCode);
        await using var check = forge.Identity.TenantDb(); var attempt = await check.IndexBuildAttempts.SingleAsync(Ct);
        Assert.Equal(Corfedo.Data.Entities.Indexing.IndexAttemptState.Reserved, attempt.State); Assert.Null(attempt.AssignedAt);
        Assert.Equal(1, (await check.CompletionCapacities.SingleAsync(Ct)).Outstanding);
        Assert.Empty(await check.AuditEvents.Where(x => x.Action == "indexing.attempt.claimed").ToArrayAsync(Ct));
    }

    // A received report keeps its original attempt identity across revocation and a replacement incarnation. Its exact replay is acknowledged
    // with the new certificate, the revoked certificate is refused, and Control accepts the build once.
    [Fact]
    public async Task Received_completion_replay_survives_revocation_and_replacement()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles);
        var old = f.Nodes.Issue("dev-indexer", NodeRole.Indexer); f.Nodes.Use("dev-indexer", NodeRole.Indexer, old);
        var (worker, report) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, f);
        var client = new BuildCoordinator.BuildCoordinatorClient(f.Channel);
        Assert.Equal(CompletionDecision.Received, (await client.CompleteBuildAsync(report, f.Headers(), cancellationToken: Ct)).Decision);
        var revoked = await f.RevokeAsync(worker.Node.NodeId);
        var renewed = IssueAfter(f, worker.Node.NodeId, NodeRole.Indexer, revoked.RevokedBefore!.Value);
        f.Nodes.Use(worker.Node.NodeId, NodeRole.Indexer, renewed);
        var replacement = worker.Clone(); replacement.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(replacement, f.Headers(), cancellationToken: Ct)).Decision);
        f.Nodes.Use(worker.Node.NodeId, NodeRole.Indexer, old);
        await Unauthenticated(() => client.CompleteBuildAsync(report, f.Headers()).ResponseAsync);
        f.Nodes.Use(worker.Node.NodeId, NodeRole.Indexer, renewed);
        Assert.Equal(CompletionDecision.Received, (await client.CompleteBuildAsync(report, f.Headers(), cancellationToken: Ct)).Decision);
        await f.ProcessCompletionsAsync(Ct);
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await client.CompleteBuildAsync(report, f.Headers(), cancellationToken: Ct)).Decision);
        await using var check = forge.Identity.TenantDb();
        Assert.Single(await check.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(Ct));
        Assert.Equal(0, (await check.CompletionCapacities.SingleAsync(Ct)).Outstanding);
    }

    // Authentication before a node-lock wait cannot authorize a mutation after a revocation committed by the lock holder. The blocked heartbeat
    // fails and leaves its sequence unchanged.
    [Fact]
    public async Task Heartbeat_rechecks_revocation_after_node_lock_wait()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var node = EngineControlFixture.Registration();
        await f.Client.RegisterNodeAsync(node, f.Headers(), cancellationToken: Ct);
        await using var blocker = f.Identity.SystemDb(); await using var transaction = await blocker.Database.BeginTransactionAsync(Ct);
        await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"engine-node:" + node.Node.NodeId}, 0))", Ct);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = f.Destination.InvokeSystemAsync(new HeartbeatEngineNode { Caller = EngineControlFixture.Caller(node.Node),
            Input = new() { Node = node.Node, Sequence = 1 } }, cancellationToken: timeout.Token).AsTask();
        try
        {
            await Eventual.UntilAsync(async () => {
                await using var probe = f.Identity.SystemDb();
                return await probe.Database.SqlQueryRaw<bool>("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock') AS \"Value\"").SingleAsync(timeout.Token);
            }, "heartbeat waiting on node authority", TimeSpan.FromSeconds(5));
            await blocker.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE serving.engine_nodes SET "RevokedBefore" = clock_timestamp() WHERE "NodeId" = {node.Node.NodeId}
                """, Ct);
            await transaction.CommitAsync(Ct);
        }
        finally { await transaction.DisposeAsync(); }
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() => pending)).Code);
        await using var check = f.Identity.SystemDb(); Assert.Equal(0UL, (await check.EngineNodes.SingleAsync(Ct)).HeartbeatSequence);
    }

    // A revocation whose node change has not reached Control yet must still block a READY target's publication before any sweep; the sweep
    // then withdraws routability, which closes existing Gateway routes, without changing the published identity.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Revocation_fences_publication_before_the_health_sweep_and_routes_at_it(bool published)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        async Task<RepositoryReadRoute> Route() => Assert.Single((await f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = [f.RepositoryId] })).Repositories);
        if (published)
        {
            Assert.True(await f.PublishAsync(build)); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
            await f.Forge.WaitForReadStateAsync();
            Assert.NotNull((await Route()).Node);
        }
        await using (var db = f.Forge.Identity.SystemDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE serving.engine_nodes SET "RevokedBefore" = clock_timestamp() WHERE "NodeId" = {node.Node.NodeId}
                """, Ct);
        Assert.False(await f.PublishAsync(build));
        await Unauthenticated(() => f.Control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, f.Headers(node.Node.NodeId)).ResponseAsync);
        Assert.True(await f.Control.Destination.InvokeSystemAsync(new AssessNodeHealth { NodeId = node.Node.NodeId }, cancellationToken: Ct));
        Assert.False(await f.Control.Destination.InvokeSystemAsync(new AssessNodeHealth { NodeId = node.Node.NodeId }, cancellationToken: Ct));
        await f.Forge.WaitForReadStateAsync();
        if (published) { var route = await Route(); Assert.Equal(build.TargetBuildId, route.BuildId); Assert.Null(route.Node); }
        await using var check = f.Forge.Identity.SystemDb(); var row = await check.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, Ct);
        Assert.False(row.Routable); Assert.Equal(EngineNodeHealth.Missing, row.Health);
    }

    [Fact]
    public async Task Revoking_an_unknown_node_is_not_found()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => f.RevokeAsync("never-registered"))).Code);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => f.StatusAsync("never-registered"))).Code);
    }

    // A Gateway dials the node's HTTPS root and checks only its engine identity there, so the endpoint must be exactly that.
    [Theory]
    [InlineData("http://search.example:8443")]
    [InlineData("https://search.example:8443/engine")]
    [InlineData("https://user@search.example:8443")]
    [InlineData("https://search.example:8443/?x=1")]
    public async Task Search_registration_needs_an_https_root_endpoint(string endpoint)
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var node = EngineControlFixture.Registration(NodeRole.Search);
        node.AdvertisedEndpoint = endpoint;
        var response = await f.Client.RegisterNodeAsync(node, f.Headers(NodeRole.Search), cancellationToken: Ct);
        Assert.Equal(LifecycleDecision.Rejected, response.Decision); Assert.Equal(RegistrationRejectionReason.InvalidCapabilities, response.RejectionReason);
        await using var db = f.Identity.SystemDb(); Assert.Empty(await db.EngineNodes.ToArrayAsync(Ct));
    }

    // A failure after the first registration's save rolls back the node row and its admission audit together.
    [Fact]
    public async Task First_registration_rolls_back_the_node_and_its_admission()
    {
        var fault = new RollbackAfterSave(async (db, ct) => Assert.Single(await db.EngineNodes.ToArrayAsync(ct)),
            db => db.ChangeTracker.Entries<Corfedo.Data.Entities.Audit.AuditEvent>().Any(x => x.Entity.Action == "engine.node.admit"));
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations, fault); var node = EngineControlFixture.Registration(NodeRole.Search);
        await Assert.ThrowsAsync<InjectedCommitFailure>(() => f.Destination.InvokeSystemAsync(new RegisterEngineNode { Input = node,
            Caller = EngineControlFixture.Caller(node.Node, NodeRole.Search) }, cancellationToken: Ct).AsTask());
        await using var check = f.Identity.SystemDb();
        Assert.Empty(await check.EngineNodes.ToArrayAsync(Ct)); Assert.Empty(await check.EngineIncarnations.ToArrayAsync(Ct));
        Assert.Empty(await check.AuditEvents.Where(x => x.Action == "engine.node.admit").ToArrayAsync(Ct)); Assert.True(fault.Observed);
    }

    // A certificate whose validity starts after the revocation, on whole seconds as X.509 records it; the process clock moves to its start.
    private static System.Security.Cryptography.X509Certificates.X509Certificate2 IssueAfter(EngineControlFixture f, string nodeId, NodeRole role, DateTimeOffset revokedBefore)
    {
        var notBefore = new DateTimeOffset(revokedBefore.UtcTicks - revokedBefore.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero).AddSeconds(1);
        var lag = notBefore - f.Clock.GetUtcNow();
        if (lag > TimeSpan.Zero) f.Clock.Advance(lag);
        return f.Nodes.Issue(nodeId, role, notBefore: notBefore);
    }

    private static async Task Unauthenticated<T>(Func<Task<T>> action) =>
        Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(action)).StatusCode);
}
