using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Reconciliation;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Controller;

[Trait("Category", "Integration")]
public sealed class FleetAssignmentBoundsTests
{
    // Each preferred node has room for the build's shards in its bytes, shard count and resident memory, so the candidate query admits it,
    // but not for the tenant's module index rebuild beside them. The planner must refuse it in Fits and reach the spare, including beyond a
    // complete 100-node candidate page.
    [Theory]
    [InlineData(1)][InlineData(100)]
    public async Task Candidates_without_room_for_a_rebuild_do_not_hide_usable_capacity(int fullNodes)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var build = await f.AcceptAsync();
        await using var system = f.Forge.Identity.SystemDb();
        var first = await RegisterAsync(f, "capacity-000");
        for (var i = 1; i < fullNodes; i++) await RegisterAsync(f, $"capacity-{i:000}");
        // A declared zone ranks the full nodes before the spare, regardless of the latter's lower normalized load.
        await system.EngineNodes.Where(n => n.NodeId.StartsWith("capacity-"))
            .ExecuteUpdateAsync(u => u.SetProperty(n => n.ManagedMemoryBytes, EngineLimits.ModuleIndexBuildBytes).SetProperty(n => n.Zone, "preferred"), ct);
        var spare = await RegisterAsync(f, "capacity-spare");
        await system.EngineNodes.ExecuteUpdateAsync(u => u.SetProperty(n => n.LastHeartbeatAt, DateTimeOffset.UtcNow), ct);
        var before = await f.SnapshotAsync(first);
        Assert.Empty(before.Search);
        var claim = Assert.IsType<FleetRepositoryRun>(await f.ClaimAsync(build));
        Assert.True(await f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = claim }, ct));
        await using var db = f.Forge.Identity.TenantDb();
        Assert.All(await db.DesiredPlacements.Where(p => p.RepositoryId == f.RepositoryId).ToArrayAsync(ct), p => Assert.Equal(spare.Node.NodeId, p.NodeId));
        Assert.Equal(before, await f.SnapshotAsync(first));
        Assert.Equal(2, (await f.SnapshotAsync(spare)).Search.Count);
        Assert.Null((await db.RepositoryPublications.SingleAsync(p => p.RepositoryId == f.RepositoryId, ct)).ServingBuildId);
    }

    private static async Task<RegisterNodeRequest> RegisterAsync(ServingFixture f, string id)
    {
        var node = EngineControlFixture.Registration(NodeRole.Search); node.Node.NodeId = id;
        Assert.Equal(LifecycleDecision.Accepted, (await f.Control.Destination.InvokeSystemAsync(new RegisterEngineNode
        { Caller = EngineControlFixture.Caller(node.Node, NodeRole.Search), Input = node })).Decision);
        return node;
    }
}
