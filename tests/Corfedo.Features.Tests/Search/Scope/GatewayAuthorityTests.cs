using Corfedo.Features.Search.State;
using Corfedo.Runtime.Authorization;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Search.Scope;

[Trait("Category", "Integration")]
public sealed class GatewayAuthorityTests
{
    // Cold product admission uses one bounded statement regardless of catalogue size.
    [Theory]
    [InlineData(1)] [InlineData(10001)]
    public async Task Compact_read_has_one_statement_and_no_repository_materialization(int repositoryCount)
    {
        await using var identity = await IdentityFixture.CreateAsync();
        await using (var setup = identity.TenantDb())
        {
            setup.AddRange(Enumerable.Range(1, repositoryCount).Select(id => CatalogTestData.NewRepository(identity.Tenant, id.ToString())));
            await setup.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var capture = new DatabaseCommandCapture();
        var value = await ReadAsync(identity, capture);
        Assert.Equal(identity.Actor, value.Caller.ActorId); Assert.Empty(value.Nodes);

        AssertCompact(capture);
    }

    // Product state denies access in one statement even when the access revision is unchanged.
    [Theory]
    [InlineData("actor-disabled")]
    [InlineData("membership-suspended")] [InlineData("tenant-suspended")]
    public async Task Live_product_state_never_depends_on_a_cached_permission_set(string fault)
    {
        await using var identity = await IdentityFixture.CreateAsync(); var capture = new DatabaseCommandCapture();
        var initial = await ReadAsync(identity, capture);
        await using (var setup = identity.SystemDb())
        {
            switch (fault)
            {
                case "actor-disabled": (await setup.Actors.SingleAsync(x => x.ActorId == identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).State = ActorState.Disabled; break;
                case "membership-suspended":
                    await using (var tenant = identity.TenantDb())
                    { (await tenant.Memberships.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State = MembershipState.Suspended; await tenant.SaveChangesAsync(TestContext.Current.CancellationToken); }
                    break;
                case "tenant-suspended":
                    await using (var tenant = identity.TenantDb())
                    { (await tenant.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State = TenantState.Suspended; await tenant.SaveChangesAsync(TestContext.Current.CancellationToken); }
                    break;
            }
            await setup.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        capture.Reset();
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => ReadAsync(identity, capture))).Code);
        AssertCompact(capture);
        await using var check = identity.TenantDb();
        Assert.Equal(initial.Caller.AccessRevision, (await check.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
    }

    // Only requested node metadata is returned; full READY renewals are visible without placements, and credential expiry makes the node unroutable at Control's next assessment.
    [Fact]
    public async Task Node_metadata_qualifies_exact_incarnation_credential_and_readiness_in_one_read()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        await f.RegisterSearchAsync("dev-search-2"); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); await f.PublishAsync(build);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        var capture = new DatabaseCommandCapture();
        var initial = await ReadAsync(f.Forge.Identity, capture, [node.Node.NodeId]);
        var admitted = Assert.Single(initial.Nodes); Assert.True(admitted.Routable);
        Assert.Equal(EngineGuid.FromBytes(node.Node.Incarnation), admitted.Incarnation);
        Assert.Equal(admitted.Incarnation, admitted.ReadinessIncarnation); Assert.Equal(admitted.SnapshotRevision, admitted.ReadinessRevision);
        Assert.NotNull(admitted.LastReadinessAt); AssertCompact(capture);
        capture.Reset();
        Assert.Equal(2, (await ReadAsync(f.Forge.Identity, capture, [node.Node.NodeId, "dev-search-2"])).Nodes.Count); AssertCompact(capture);
        capture.Reset(); Assert.Empty((await ReadAsync(f.Forge.Identity, capture, ["missing-node"])).Nodes); AssertCompact(capture);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        capture.Reset(); var renewed = Assert.Single((await ReadAsync(f.Forge.Identity, capture, [node.Node.NodeId])).Nodes);
        Assert.Equal(admitted.AuthorityRevision, renewed.AuthorityRevision); Assert.Equal(admitted.SnapshotRevision, renewed.SnapshotRevision);
        Assert.True(renewed.LastReadinessAt >= admitted.LastReadinessAt); AssertCompact(capture);
        // Controlled SQL revokes the node without a revision or hint: its registration is no longer admitted, so the authority read omits it,
        // and Control's assessment withdraws routability.
        await using (var setup = f.Forge.Identity.SystemDb())
            await setup.EngineNodes.Where(x => x.NodeId == node.Node.NodeId).ExecuteUpdateAsync(u =>
                u.SetProperty(x => x.RevokedBefore, DateTimeOffset.UtcNow.AddSeconds(1)), cancellationToken: TestContext.Current.CancellationToken);
        capture.Reset(); Assert.Empty((await ReadAsync(f.Forge.Identity, capture, [node.Node.NodeId])).Nodes); AssertCompact(capture);
        await f.SweepAsync();
        await using var check = f.Forge.Identity.SystemDb();
        Assert.False((await check.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, TestContext.Current.CancellationToken)).Routable);
    }

    private static async Task<ReadAuthorityView> ReadAsync(IdentityFixture identity, DatabaseCommandCapture capture, string[]? nodeIds = null)
    {
        var options = new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(identity.Database.ConnectionString)).AddInterceptors(capture);
        await using var db = new CorfedoDbContext(options.Options, new() { Kind = DatabaseAccessKind.Tenant, TenantId = identity.Tenant, ActorId = identity.Actor });
        ReadAuthorityView value;
        if (nodeIds is not null)
            value = new() { Caller = null!, Nodes = await NodeAuthorityQuery.Read(db, nodeIds).ToArrayAsync() };
        else
        {
            var caller = await ProductAccessQueries.Members(db, identity.Tenant, identity.Actor).SingleOrDefaultAsync()
                ?? throw new OperationFailure(FailureCode.PermissionDenied, "Current repository access is required.");
            value = new() { Caller = caller, Nodes = [] };
        }
        Assert.Null(db.Database.CurrentTransaction); Assert.Empty(db.ChangeTracker.Entries()); return value;
    }
    private static void AssertCompact(DatabaseCommandCapture capture)
    {
        var sql = Assert.Single(capture.Commands);
        foreach (var table in new[] { "catalog.repositories", "indexing.artifacts", "serving.desired_placements", "serving.observed_placements", "secrets." })
            Assert.DoesNotContain(table, sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FOR UPDATE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, capture.TransactionStarts); Assert.Equal(0, capture.TransactionCommits); Assert.Equal(0, capture.TransactionRollbacks);
    }
}
