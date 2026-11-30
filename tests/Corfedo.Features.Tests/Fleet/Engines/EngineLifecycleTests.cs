using Corfedo.Features.Fleet.Nodes;
using Corfedo.Testing.Transport;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using System.Security.Cryptography;
using Corfedo.Testing.Postgres;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Fleet.Engines;

[Trait("Category", "Integration")]
public sealed class EngineLifecycleTests
{
    [Theory]
    [InlineData(NodeRole.Indexer)]
    [InlineData(NodeRole.Search)]
    public async Task Registration_is_durable_idempotent_and_fences_retired_incarnations(NodeRole role)
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var request = EngineControlFixture.Registration(role); var headers = f.Headers(role);
        var result = await f.Client.RegisterNodeAsync(request, headers, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(LifecycleDecision.Accepted, result.Decision); Assert.Equal(1U, result.Selection.ProtocolVersion); Assert.Equal(1U, result.Selection.ArtifactFormat);
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(request, headers, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        await f.RestartAsync();
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(request, headers, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        var changed = request.Clone(); changed.EngineRelease = request.EngineRelease + "-test";
        Assert.Equal(LifecycleDecision.Fenced, (await f.Client.RegisterNodeAsync(changed, headers, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        var next = request.Clone(); next.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(next, headers, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        Assert.Equal(LifecycleDecision.Fenced, (await f.Client.RegisterNodeAsync(request, headers, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        Assert.Equal(LifecycleDecision.Fenced, (await f.Client.HeartbeatAsync(new() { Node = request.Node, Sequence = 1 }, headers, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        Assert.Equal(LifecycleDecision.Fenced, (await f.Client.StopNodeAsync(new() { Node = request.Node }, headers, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        await using var db = f.Identity.SystemDb(); var node = await db.EngineNodes.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, node.AuthorityRevision); Assert.Equal(EngineGuid.FromBytes(next.Node.Incarnation), node.Incarnation);
        Assert.Equal(2, await db.EngineIncarnations.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        await using var tenant = f.Identity.TenantDb();
        Assert.Empty(await tenant.EngineNodes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await tenant.EngineIncarnations.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // A repeated registration writes the registration's columns the row lost (a column added after the row was written) and records one node
    // change, so placement sees the node's capacity again; the manifest and readiness of the running process stay.
    [Fact]
    public async Task Repeated_registration_restores_registration_columns()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(assignments: 16384); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node);
        await f.ReportAsync(ServingFixture.Ready(snapshot));
        await using var db = f.Forge.Identity.SystemDb();
        var row = db.EngineNodes.AsNoTracking().Where(x => x.NodeId == node.Node.NodeId);
        await row.ExecuteUpdateAsync(u => u.SetProperty(x => x.MaximumAssignments, 0), ct);
        var before = await row.SingleAsync(ct); var changes = await NodeChanges(db, node.Node.NodeId).CountAsync(ct);
        var manifest = await db.NodeManifests.AsNoTracking().SingleAsync(x => x.NodeId == node.Node.NodeId, ct);
        Assert.NotNull(manifest.ReadinessIncarnation);

        Assert.Equal(LifecycleDecision.Accepted, (await f.Control.Client.RegisterNodeAsync(node, f.Headers(node.Node.NodeId), cancellationToken: ct)).Decision);
        var after = await row.SingleAsync(ct);
        Assert.Equal(16384, after.MaximumAssignments); Assert.Equal(before.AuthorityRevision + 1, after.AuthorityRevision);
        Assert.Equal(changes + 1, await NodeChanges(db, node.Node.NodeId).CountAsync(ct));
        Assert.Equal(after.AuthorityRevision, (await NodeChanges(db, node.Node.NodeId).OrderBy(x => x.Id).LastAsync(ct)).Revision);
        var kept = await db.NodeManifests.AsNoTracking().SingleAsync(x => x.NodeId == node.Node.NodeId, ct);
        Assert.Equal((manifest.Revision, manifest.ReadinessIncarnation, manifest.ReadinessRevision, manifest.ReadinessGeneration),
            (kept.Revision, kept.ReadinessIncarnation, kept.ReadinessRevision, kept.ReadinessGeneration));
        // The node's placements fit its restored capacity, so reconciliation keeps them.
        Assert.False(await f.ReconcileAsync(build));
        Assert.Equal(snapshot, await f.SnapshotAsync(node));
    }

    // A repeated registration of an equal row writes nothing; a lost indexer column (the default of a column added later) or a selection that
    // differs from what the node is told now is written with one node change.
    [Theory]
    [InlineData(NodeRole.Search, "none")]
    [InlineData(NodeRole.Indexer, "none")]
    [InlineData(NodeRole.Indexer, "output-revision")]
    [InlineData(NodeRole.Search, "selection")]
    public async Task Repeated_registration_writes_only_differences(NodeRole role, string lost)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var request = EngineControlFixture.Registration(role); var headers = f.Headers(role);
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(request, headers, cancellationToken: ct)).Decision);
        await using var db = f.Identity.SystemDb();
        var row = db.EngineNodes.AsNoTracking().Where(x => x.NodeId == request.Node.NodeId);
        if (lost == "output-revision") await row.ExecuteUpdateAsync(u => u.SetProperty(x => x.OutputRevision, 0), ct);
        if (lost == "selection") await row.ExecuteUpdateAsync(u => u.SetProperty(x => x.ProtocolVersion, 2), ct);
        var before = await row.SingleAsync(ct); var changes = await NodeChanges(db, request.Node.NodeId).CountAsync(ct);

        var response = await f.Client.RegisterNodeAsync(request, headers, cancellationToken: ct);
        Assert.Equal(LifecycleDecision.Accepted, response.Decision);
        var after = await row.SingleAsync(ct); var recorded = lost == "none" ? 0 : 1;
        Assert.Equal(before.AuthorityRevision + recorded, after.AuthorityRevision);
        Assert.Equal(changes + recorded, await NodeChanges(db, request.Node.NodeId).CountAsync(ct));
        Assert.Equal(role == NodeRole.Indexer ? EngineCompatibility.OutputRevision : 0, after.OutputRevision);
        Assert.Equal((int)response.Selection.ProtocolVersion, after.ProtocolVersion); Assert.Equal(1, after.ProtocolVersion);
        Assert.Equal(before.Incarnation, after.Incarnation); Assert.Equal(before.RegisteredAt, after.RegisteredAt);
    }

    // Registration stores the zone the node reports, an empty zone as none. A new incarnation that reports another zone replaces it.
    [Fact]
    public async Task Registration_stores_the_reported_zone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var headers = f.Headers(NodeRole.Search);
        await using var db = f.Identity.SystemDb();
        var request = EngineControlFixture.Registration(NodeRole.Search);
        var row = db.EngineNodes.AsNoTracking().Where(x => x.NodeId == request.Node.NodeId);
        foreach (var zone in new[] { "", "eu-central-1a", "eu-central-1b", "" })
        {
            request = request.Clone(); request.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid()); request.Zone = zone;
            Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(request, headers, cancellationToken: ct)).Decision);
            var node = await row.SingleAsync(ct);
            Assert.Equal(EngineGuid.FromBytes(request.Node.Incarnation), node.Incarnation); Assert.Equal(zone == "" ? null : zone, node.Zone);
        }
    }

    private static IQueryable<Corfedo.Data.Entities.System.ChangeFeedEntry> NodeChanges(CorfedoDbContext db, string nodeId) =>
        db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
            .Where(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.Node && x.Key == nodeId);

    // Certificate authentication precedes registration. The engine listener refuses in the handshake a connection without a
    // client certificate, with a platform profile's certificate, with an expired one or one of another CA; the call is refused when its
    // certificate names another node or role, or arrives on another listener.
    [Theory]
    [InlineData("missing", false)]
    [InlineData("profile", false)]
    [InlineData("expired", false)]
    [InlineData("other-ca", false)]
    [InlineData("wrong", true)]
    [InlineData("other-node", true)]
    [InlineData("other-role", true)]
    [InlineData("other-listener", true)]
    public async Task Certificate_authentication_precedes_registration(string scenario, bool call)
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var request = EngineControlFixture.Registration(); var headers = f.Headers();
        using var certificates = new TestCertificates(); using var other = new TestCertificates(freshAuthority: true);
        switch (scenario)
        {
            case "missing": headers = new(); break;
            case "profile": f.Nodes.Use("dev-indexer", NodeRole.Indexer, certificates.IssueProfile("control")); break;
            case "expired":
                f.Nodes.Use("dev-indexer", NodeRole.Indexer, certificates.IssueEngine("indexer", "dev-indexer",
                    notBefore: DateTimeOffset.UtcNow.AddHours(-2), notAfter: DateTimeOffset.UtcNow.AddHours(-1)));
                break;
            case "other-ca": f.Nodes.Use("dev-indexer", NodeRole.Indexer, other.IssueEngine("indexer", "dev-indexer")); break;
            case "wrong": headers = f.Headers(NodeRole.Search); break;
            case "other-node": request.Node.NodeId = "unknown"; break;
            case "other-role": request.Role = NodeRole.Search; break;
            case "other-listener": await f.UseOtherListenerAsync(); break;
        }
        var error = await Assert.ThrowsAsync<RpcException>(async () => await f.Client.RegisterNodeAsync(request, headers, cancellationToken: TestContext.Current.CancellationToken));
        if (call) Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
        else Assert.NotEqual(StatusCode.OK, error.StatusCode);
        await using var db = f.Identity.SystemDb(); Assert.Empty(await db.EngineNodes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Incompatible_registration_never_persists_authority()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var request = EngineControlFixture.Registration();
        request.SupportedArtifactFormats.Clear(); request.SupportedArtifactFormats.Add(99);
        var response = await f.Client.RegisterNodeAsync(request, f.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationRejectionReason.UnsupportedArtifactFormat, response.RejectionReason); Assert.Null(response.Selection);
        await using var db = f.Identity.SystemDb(); Assert.Empty(await db.EngineNodes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Concurrent_registration_serializes_authority_and_preserves_the_retired_incarnation_fence()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var first = EngineControlFixture.Registration(); var second = EngineControlFixture.Registration();
        var results = await Task.WhenAll(f.Client.RegisterNodeAsync(first, f.Headers(), cancellationToken: TestContext.Current.CancellationToken).ResponseAsync, f.Client.RegisterNodeAsync(second, f.Headers(), cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);
        Assert.All(results, x => Assert.Equal(LifecycleDecision.Accepted, x.Decision));
        await using var db = f.Identity.SystemDb(); var node = await db.EngineNodes.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(2, node.AuthorityRevision);
        var old = EngineGuid.ToBytes(node.Incarnation) == first.Node.Incarnation ? second : first;
        Assert.Equal(LifecycleDecision.Fenced, (await f.Client.RegisterNodeAsync(old, f.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        Assert.Equal(2, await db.EngineIncarnations.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Heartbeat_replay_does_not_extend_liveness()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var request = EngineControlFixture.Registration();
        Assert.Equal(LifecycleDecision.Reregister, (await f.Client.HeartbeatAsync(new() { Node = request.Node, Sequence = 1 }, f.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        await f.Client.RegisterNodeAsync(request, f.Headers(), cancellationToken: TestContext.Current.CancellationToken); f.Clock.Advance(TimeSpan.FromSeconds(10));
        var beat = new HeartbeatRequest { Node = request.Node, Sequence = ulong.MaxValue };
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.HeartbeatAsync(beat, f.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        DateTimeOffset observed;
        await using (var db = f.Identity.SystemDb()) observed = (await db.EngineNodes.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).LastHeartbeatAt;
        f.Clock.Advance(TimeSpan.FromSeconds(10)); await f.Client.HeartbeatAsync(beat, f.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        await using (var db = f.Identity.SystemDb()) Assert.Equal(observed, (await db.EngineNodes.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).LastHeartbeatAt);
    }

    // A failure after registration SQL saves must roll back both node and incarnation; no partially registered process may remain.
    [Fact]
    public async Task Registration_rows_rollback_together_before_acceptance()
    {
        var failure = new RollbackAfterSave(async (db, ct) =>
        { Assert.Single(await db.EngineNodes.ToArrayAsync(ct)); Assert.Single(await db.EngineIncarnations.ToArrayAsync(ct)); });
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations, failure);
        // The registration is the invocation whose save fails; the slice's background saves pass.
        using (DatabaseCommandCapture.BeginRequest())
            await Assert.ThrowsAsync<InjectedCommitFailure>(async () => await f.Destination.InvokeSystemAsync(new RegisterEngineNode { Caller = EngineControlFixture.Caller(), Input = EngineControlFixture.Registration() }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(failure.Observed);
        await using var check = f.Identity.SystemDb(); Assert.Empty(await check.EngineNodes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.EngineIncarnations.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Actor-delegated calls must not invoke privileged engine operations, and a tenant-bound System operation must retain tenant isolation.
    [Fact]
    public async Task Delegated_dispatch_cannot_invoke_system_operations_and_tenant_system_scope_retains_isolation()
    {
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations);
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await f.Destination.InvokeAsync(new RegisterEngineNode
            { Caller = EngineControlFixture.Caller(), Input = EngineControlFixture.Registration() }, new TrustedInvocation(AccessTransport.TestSender(), f.Identity.Authority), TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, error.Code);
        Assert.Equal(0, await f.Destination.InvokeSystemAsync(new SystemMembershipCount(), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, await f.Destination.InvokeSystemAsync(new TenantMembershipCount { TenantId = f.Identity.Tenant }, TestContext.Current.CancellationToken));
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(f.Identity.Database.ConnectionString), new()
            { Kind = DatabaseAccessKind.System, TenantId = f.Identity.Tenant });
        Guid secret;
        await using (var foreign = f.Identity.TenantDb(f.Identity.OtherTenant))
        {
            using var encryption = new SecretEncryption("lifecycle-test", new Dictionary<string, byte[]> { ["lifecycle-test"] = RandomNumberGenerator.GetBytes(32) });
            secret = new SecretStorage(foreign, encryption).AddTenant(f.Identity.OtherTenant, ForgeCredentialKinds.SecretPurpose(ForgeCredentialKind.GitHubApp), "{}"u8);
            await foreign.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        // The row is valid for the foreign tenant; the system scope bound to another tenant still rejects it before writing.
        db.ForgeConnections.Add(new() { ForgeConnectionId = Guid.NewGuid(), TenantId = f.Identity.OtherTenant,
            ForgeOrigin = "https://example.test", Name = "Foreign", CredentialKind = ForgeCredentialKind.GitHubApp, CredentialRef = secret, BudgetScope = "test" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
    }
}

[Operation("test.system_membership_count", PlatformRole.Control)]
public sealed record SystemMembershipCount : IInstallationOperation<int>;
[Operation("test.tenant_membership_count", PlatformRole.Control)]
public sealed record TenantMembershipCount : ITenantSystemOperation<int> { public required Guid TenantId { get; init; } }
public sealed class SystemMembershipCountHandler(CorfedoDbContext db, InvocationContext invocation)
    : IOperationHandler<SystemMembershipCount, int>, IOperationHandler<TenantMembershipCount, int>
{
    public ValueTask<int> Handle(SystemMembershipCount request, CancellationToken cancellationToken) => CountAsync(cancellationToken);

    public ValueTask<int> Handle(TenantMembershipCount request, CancellationToken cancellationToken) => CountAsync(cancellationToken);

    private async ValueTask<int> CountAsync(CancellationToken cancellationToken)
    {
        Assert.Throws<InvalidOperationException>(() => invocation.Authority);
        return await db.Memberships.CountAsync(cancellationToken);
    }
}
