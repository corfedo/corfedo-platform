using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Search.State;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Testing.Hosting.Sources;

public static class ReadStateTestSupport
{
    public static async Task WaitForFeedAsync(this ForgeTestFixture fixture)
    {
        await using var db = fixture.Identity.SystemDb();
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
        var clock = fixture.GatewayServices.GetRequiredService<ChangeFeedClock>();
        await Eventual.UntilAsync(() => Task.FromResult(clock.AppliedThrough >= now), "committed feed application");
    }

    // Synchronizes fixtures with committed feed application and background routing, including the recaptures that placement
    // changes request, before measuring a request.
    public static async Task WaitForReadStateAsync(this ForgeTestFixture fixture)
    {
        await using var db = fixture.Identity.TenantDb();
        var routing = await db.TenantRoutingStates.Select(x => (long?)x.Revision).SingleOrDefaultAsync() ?? 0;
        var catalogue = await db.TenantCatalogueStates.Select(x => x.Revision).SingleAsync();
        var policy = await db.ServingPolicies.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).Select(x => x.Revision).SingleAsync();
        var ids = await db.EngineNodes.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
            .Where(x => x.Role == EngineNodeRole.Search).Select(x => x.NodeId).ToArrayAsync();
        var expected = await NodeAuthorityQuery.Read(db, ids).ToArrayAsync();
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
        var clock = fixture.GatewayServices.GetRequiredService<ChangeFeedClock>();
        var routes = fixture.GatewayServices.GetRequiredService<RoutingStore>();
        var nodes = fixture.GatewayServices.GetRequiredService<NodeStore>();
        // A routing capture may take up to the store's rebuild timeout; large seeds under suite load come close to it.
        var budget = fixture.GatewayServices.GetRequiredService<RoutingStoreOptions>().RebuildTimeout;
        await Eventual.UntilAsync(() =>
        {
            var current = routes.Capture(fixture.Identity.Tenant);
            var ready = clock.AppliedThrough >= now && routes.Settled && current.Key.RoutingRevision >= routing
                && current.Key.CatalogueRevision >= catalogue && routes.PolicyRevision >= policy
                && expected.All(node => nodes.Nodes.TryGetValue(node.NodeId, out var value) && (value.AuthorityRevision > node.AuthorityRevision || Same(node, value)))
                && current.Nodes.Values.All(node => nodes.Nodes.TryGetValue(node.NodeId, out var value) && Same(node, value));
            if (!ready) throw new InvalidOperationException($"Read state: feed={clock.AppliedThrough >= now}, settled={routes.Settled}, routing={current.Key.RoutingRevision}/{routing}, catalogue={current.Key.CatalogueRevision}/{catalogue}, policy={routes.PolicyRevision}/{policy}, nodes={expected.Length}/{nodes.Nodes.Count}, captured={current.Nodes.Count}.");
            return Task.FromResult(true);
        }, "committed read state", budget);
    }

    // Routing eligibility ignores authority revisions; synchronization also waits for the capture that follows every announced node change.
    private static bool Same(NodeAuthority captured, NodeAuthority current) =>
        RoutingView.SameQualification(captured, current) && captured.AuthorityRevision == current.AuthorityRevision;
}
