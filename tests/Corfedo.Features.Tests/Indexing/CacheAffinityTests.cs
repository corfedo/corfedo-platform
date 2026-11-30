using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.CachePurges;
using Corfedo.Testing.Hosting.Events;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Tests.Indexing;

[Collection("Indexing admission")]
[Trait("Category", "Integration")]
public sealed class CacheAffinityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Task<EngineControlFixture> Control(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: forge.ObservedConnectionString);
    private static ClaimBuildsRequest Claim(RegisterNodeRequest node) => new() { Node = node.Node, AvailableSlots = node.Indexer.Slots };
    private static RegisterNodeRequest Registration(Guid? cache)
    {
        var node = EngineControlFixture.Registration();
        if (cache is { } id) node.Indexer.CacheId = EngineGuid.ToBytes(id);
        return node;
    }

    /// <summary>Discovers repositories 42.. and requests one build each, in this order; returns the builds by repository index.</summary>
    private static async Task<BuildCandidate[]> BuildsAsync(ForgeTestFixture forge, int count)
    {
        var repositories = Enumerable.Range(42, count).Select(id => ForgeTestFixture.Repository(id)).ToArray();
        forge.Pages[1] = new() { HasMore = false, Repositories = [.. repositories] };
        foreach (var repository in repositories) forge.BuildRepositories.Add(repository.ExternalRepositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture), repository);
        await forge.DiscoverAsync(await forge.CreateRuleAsync());
        var listed = (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority, Ct)).Repositories;
        var builds = new List<BuildCandidate>();
        foreach (var repository in repositories)
        {
            var id = listed.Single(x => x.Name == "forge.example/" + repository.FullName).RepositoryId;
            var build = (await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = id, ExpectedConfigurationRevision = 1,
                IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, Ct)).Build;
            builds.Add(new() { TenantId = forge.Identity.Tenant, RepositoryId = id, BuildId = build.BuildId });
        }
        // Distinct request times keep the window order independent of commit timing.
        await using var db = forge.Identity.SystemDb();
        for (var i = 0; i < builds.Count; i++)
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE indexing.builds SET \"RequestedAt\" = clock_timestamp() - make_interval(secs => {10 - i}) WHERE \"BuildId\" = {builds[i].BuildId}", Ct);
        return [.. builds];
    }

    /// <summary>An indexer that is not the claimer, with one slot; <paramref name="busy"/> occupies it, <paramref name="stale"/> misses heartbeats.</summary>
    private static async Task NodeAsync(ForgeTestFixture forge, string nodeId, Guid cache, BuildCandidate occupying, bool busy = false, bool stale = false)
    {
        await using var db = forge.Identity.SystemDb();
        var now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(Ct);
        var incarnation = Guid.NewGuid();
        db.EngineNodes.Add(new() { NodeId = nodeId, Role = EngineNodeRole.Indexer, Incarnation = incarnation, State = EngineNodeState.Active, EngineRelease = EngineControlFixture.Release,
            ProtocolVersion = 1, ArtifactFormat = 1, OutputRevision = Corfedo.Features.Engine.EngineCompatibility.OutputRevision, Slots = 1, MaximumBuildMemoryBytes = 1024 * 1024 * 1024, StorageBackends = ["shared"], CacheId = cache,
            RegisteredAt = now, LastHeartbeatAt = stale ? now.AddMinutes(-5) : now });
        db.EngineIncarnations.Add(new() { NodeId = nodeId, Incarnation = incarnation, RegistrationHash = new byte[32], RegisteredAt = now });
        await db.SaveChangesAsync(Ct);
        if (busy) await AttemptAsync(forge, occupying, nodeId, incarnation, null, 50, IndexAttemptState.Running, now);
    }

    private static async Task AcceptedAsync(ForgeTestFixture forge, BuildCandidate build, Guid? cache, int number, TimeSpan age)
    {
        await using var db = forge.Identity.SystemDb();
        var now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(Ct);
        var node = await db.EngineNodes.AsNoTracking().SingleAsync(x => x.NodeId == "dev-indexer", Ct);
        await AttemptAsync(forge, build, node.NodeId, node.Incarnation, cache, number, IndexAttemptState.Accepted, now - age);
    }

    // Attempt rows written directly stand for earlier history; this is not how claims create attempts. A running attempt holds its
    // output cap; an accepted one carries its received manifest completion.
    private static async Task AttemptAsync(ForgeTestFixture forge, BuildCandidate build, string worker, Guid incarnation, Guid? cache, int number,
        IndexAttemptState state, DateTimeOffset at)
    {
        await using var db = forge.Identity.SystemDb();
        var accepted = state == IndexAttemptState.Accepted;
        db.IndexBuildAttempts.Add(new() { TenantId = build.TenantId, RepositoryId = build.RepositoryId, BuildId = build.BuildId, AttemptNumber = number,
            WorkerId = worker, WorkerIncarnation = incarnation, CacheId = cache, CreatedAt = at.AddMinutes(-1), AssignedAt = at.AddMinutes(-1),
            State = state, OutputBackend = "shared", OutputKeyPrefix = $"attempts/history/{Guid.NewGuid():N}",
            MaximumOutputBytes = 1024, CompletionCapacityHeld = !accepted, StorageChargeBytes = accepted ? 0 : 1024,
            CompletionId = accepted ? Guid.NewGuid() : null, CompletionFingerprint = accepted ? new byte[32] : null, CompletedAt = accepted ? at : null,
            CompletionReceivedAt = accepted ? at : null, CompletionOutcomeKind = accepted ? (int)CompleteBuildRequest.OutcomeOneofCase.Manifest : null,
            CompletionPayloadVersion = accepted ? 1 : null, CompletionPayload = accepted ? [1] : null });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<Guid[]> SelectAsync(EngineControlFixture control, RegisterNodeRequest node) =>
        [.. (await control.Destination.InvokeSystemAsync(new SelectBuildCandidates { Caller = EngineControlFixture.Caller(), Input = Claim(node) }, cancellationToken: Ct))
            .Select(x => x.BuildId)];

    // Window order: the claimer's cache; no preference, an absent cache or a stale one; busy preferred caches. A preferred cache with
    // a free live indexer holds its build back for the affinity window, counted from the later of request and claim-not-before.
    [Fact]
    public async Task Candidates_are_ordered_by_the_claimers_cache_and_held_for_free_preferred_caches()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var builds = await BuildsAsync(forge, 7);
        Guid mine = Guid.NewGuid(), free = Guid.NewGuid(), busy = Guid.NewGuid(), stale = Guid.NewGuid(), ephemeral = Guid.NewGuid();
        var node = Registration(mine);
        await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: Ct);
        // The latest accepted attempt decides: builds[0] moved from the free cache to the claimer's.
        await AcceptedAsync(forge, builds[0], free, 90, TimeSpan.FromHours(2)); await AcceptedAsync(forge, builds[0], mine, 91, TimeSpan.FromHours(1));
        await AcceptedAsync(forge, builds[2], free, 90, TimeSpan.FromHours(1));
        await AcceptedAsync(forge, builds[3], busy, 90, TimeSpan.FromHours(1));
        await AcceptedAsync(forge, builds[4], stale, 90, TimeSpan.FromHours(1));
        await AcceptedAsync(forge, builds[5], ephemeral, 90, TimeSpan.FromHours(1));
        await AcceptedAsync(forge, builds[6], mine, 90, TimeSpan.FromHours(1));
        // Two indexers share each cache: the free cache has one free indexer, the busy cache none.
        await NodeAsync(forge, "free-a", free, builds[2], busy: true); await NodeAsync(forge, "free-b", free, builds[2]);
        await NodeAsync(forge, "busy-a", busy, builds[3], busy: true); await NodeAsync(forge, "busy-b", busy, builds[4], busy: true);
        await NodeAsync(forge, "stale", stale, builds[4], stale: true);
        Guid[] Ids(params int[] indexes) => [.. indexes.Select(i => builds[i].BuildId)];

        Assert.Equal(Ids(0, 6, 1, 4, 5, 3), await SelectAsync(control, node));

        await using (var db = forge.Identity.SystemDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE indexing.builds SET "RequestedAt" = clock_timestamp() - interval '30 seconds' WHERE "BuildId" = {builds[2].BuildId}
                """, Ct);
        await BuildLeaseRecords.DueAsync(control, builds[2].BuildId, TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(Ids(0, 6, 1, 4, 5, 3), await SelectAsync(control, node));
        await BuildLeaseRecords.DueAsync(control, builds[2].BuildId, TimeSpan.FromSeconds(16), Ct);
        Assert.Equal(Ids(0, 6, 2, 1, 4, 5, 3), await SelectAsync(control, node));

        // Without a cache the claimer prefers nothing, its earlier cache has no live indexer, and free preferred caches still hold back.
        var plain = Registration(null); plain.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        await control.Client.RegisterNodeAsync(plain, control.Headers(), cancellationToken: Ct);
        Assert.Equal(Ids(2, 0, 1, 4, 5, 6, 3), await SelectAsync(control, plain));
    }

    // Registration stores the cache ID; a claim records it on the attempt.
    [Fact]
    public async Task Claims_record_the_registered_cache_id_on_the_attempt()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        await forge.Gateway(false).InvokeAsync(await forge.CreateBuildRequestAsync(), forge.Identity.Authority, Ct);
        var cache = Guid.NewGuid(); var node = Registration(cache);
        await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: Ct);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Single((await client.ClaimBuildsAsync(Claim(node), control.Headers(), cancellationToken: Ct)).Assignments);
        await using var db = forge.Identity.SystemDb();
        Assert.Equal(cache, (await db.EngineNodes.SingleAsync(x => x.NodeId == node.Node.NodeId, Ct)).CacheId);
        Assert.Equal(cache, (await db.IndexBuildAttempts.IgnoreQueryFilters().SingleAsync(Ct)).CacheId);
        var invalid = Registration(null); invalid.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid()); invalid.Indexer.CacheId = Google.Protobuf.ByteString.CopyFrom(1, 2, 3);
        Assert.Equal(RegistrationRejectionReason.InvalidCapabilities,
            (await control.Client.RegisterNodeAsync(invalid, control.Headers(), cancellationToken: Ct)).RejectionReason);
    }

    // Repository deletion appends to the feed. Pages follow the position; a new cache gets the latest sequence; retention keeps
    // the newest entry, and positions before the retained feed or beyond its end have expired.
    [Fact]
    public async Task Deleted_repositories_reach_the_purge_feed_with_paging_expiry_and_retention()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var builds = await BuildsAsync(forge, 3);
        var node = Registration(Guid.NewGuid());
        await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: Ct);
        foreach (var build in builds)
        {
            await using var read = forge.Identity.TenantDb();
            var repository = await read.Repositories.AsNoTracking().SingleAsync(x => x.RepositoryId == build.RepositoryId, Ct);
            var deleted = await forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = repository.RepositoryId, ExpectedRevision = repository.Revision },
                forge.Identity.Authority, Ct);
            await RepositoryDeletionEvents.DeliverAsync(control.Destination, build.TenantId, build.RepositoryId, deleted.FenceRevision, Ct);
        }
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        async Task<ListCachePurgesResponse> List(ulong? after, uint size = 2)
        {
            var request = new ListCachePurgesRequest { Node = node.Node, PageSize = size };
            if (after is { } position) request.AfterSequence = position;
            return await client.ListCachePurgesAsync(request, control.Headers(), cancellationToken: Ct);
        }
        var start = await List(null);
        Assert.Empty(start.Purges); Assert.False(start.PositionExpired);
        var latest = start.LatestSequence;
        var first = await List(latest - 3);
        Assert.True(first.More); Assert.False(first.PositionExpired);
        Assert.Equal([builds[0].RepositoryId, builds[1].RepositoryId], first.Purges.Select(x => (long)x.RepositoryId));
        Assert.All(first.Purges, x => Assert.Equal(EngineGuid.ToBytes(forge.Identity.Tenant), x.TenantId));
        var second = await List(first.Purges[^1].Sequence);
        Assert.False(second.More); Assert.Equal(latest, Assert.Single(second.Purges).Sequence);
        Assert.Empty((await List(latest)).Purges);
        Assert.True((await List(latest + 1)).PositionExpired);

        await using var db = forge.Identity.SystemDb();
        await db.Database.ExecuteSqlRawAsync("UPDATE indexing.cache_purges SET \"CreatedAt\" = clock_timestamp() - interval '31 days'", Ct);
        Assert.Equal(2, await CachePurgeRetentionExecutor.DeleteExpiredAsync(db, TimeSpan.FromDays(30), Ct));
        Assert.Equal((long)latest, (await db.CachePurges.IgnoreQueryFilters().SingleAsync(Ct)).Sequence);
        Assert.True((await List(latest - 2)).PositionExpired);
        var current = await List(latest - 1);
        Assert.False(current.PositionExpired); Assert.Single(current.Purges);
        Assert.Equal(latest, (await List(null)).LatestSequence);

        var stale = node.Clone(); stale.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        var error = await Assert.ThrowsAsync<RpcException>(async () => await client.ListCachePurgesAsync(
            new ListCachePurgesRequest { Node = stale.Node, PageSize = 2 }, control.Headers(), cancellationToken: Ct));
        Assert.Equal(StatusCode.Unavailable, error.StatusCode);
    }
}
