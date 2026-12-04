using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet;
using Corfedo.Features.Fleet.Reconciliation;

namespace Corfedo.Features.Tests.Fleet.Serving;

// Placement admits a node's memory with the engine's load charges: the resident bytes of every placement plus one shard load envelope
// (EngineLimits.ShardLoadBytes) stay within the managed memory the node registered. The plans run on in-memory rows.
public sealed class NodeCapacityTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-18T12:00:00Z");
    private static readonly Guid Tenant = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid Other = Guid.Parse("66666666-7777-4888-9999-000000000000");
    private const long ShardSize = 10_000, ShardResident = 50_001;
    private const decimal Disk = 1L << 40;

    private static EngineNode Node(string id, decimal memory) => new()
    {
        NodeId = id, Role = EngineNodeRole.Search, State = EngineNodeState.Active, LastHeartbeatAt = Now, ProtocolVersion = 1, ArtifactFormat = 1,
        SupportedArtifactFormats = [1], StorageBackends = ["shared"], MaximumArtifactBytes = 1L << 30, MaximumAssignments = 4096,
        MaximumDiskBytes = Disk, ManagedMemoryBytes = memory
    };

    private static (IndexBuild Build, IndexArtifact[] Artifacts) Build(long repository, int shards = 2, Guid? tenant = null)
    {
        var owner = tenant ?? Tenant;
        var build = new IndexBuild { BuildId = Guid.NewGuid(), TenantId = owner, RepositoryId = repository, Generation = 1, State = IndexBuildState.Accepted,
            AcceptedManifestHash = Enumerable.Repeat((byte)repository, 32).ToArray(), PinnedCommit = new string('a', 40),
            ArtifactFormat = EngineCompatibility.BuildArtifactFormat, OutputRevision = EngineCompatibility.OutputRevision };
        IndexArtifact Artifact(IndexArtifactKind kind, int ordinal) => new()
        {
            BuildId = build.BuildId, TenantId = owner, RepositoryId = repository, AttemptNumber = 1, Kind = kind, Ordinal = ordinal, ArtifactId = Guid.NewGuid(),
            PartitionCount = kind == IndexArtifactKind.Shard ? shards : null, ContentHash = kind == IndexArtifactKind.BuildManifest ? build.AcceptedManifestHash : new byte[32],
            FormatVersion = 1, StorageBackend = "shared", StorageKey = $"k/{Guid.NewGuid():N}",
            SizeBytes = kind == IndexArtifactKind.Shard ? ShardSize : 100, ResidentBytes = kind == IndexArtifactKind.Shard ? ShardResident : 0
        };
        return (build, [.. Enumerable.Range(0, shards).Select(i => Artifact(IndexArtifactKind.Shard, i)), Artifact(IndexArtifactKind.BuildManifest, 0)]);
    }

    private static RepositoryPlacementPlan Plan(EngineNode node, RepositoryPublication publication, (IndexBuild Build, IndexArtifact[] Artifacts)[] builds,
        DesiredPlacement[] existing, NodeReservation? usage = null) =>
        new(new Repository { RepositoryId = 1, TenantId = Tenant, Lifecycle = RepositoryLifecycle.Active, DesiredGeneration = 1 }, true, publication,
            new ServingPolicyState(), new FleetPolicy(), [node], builds.Select(b => b.Build).ToArray(), builds.SelectMany(b => b.Artifacts).ToArray(),
            existing, usage is null ? [] : [usage], [], [], Now, FleetObservationWindow.None);

    private static DesiredPlacement[] Placed(string node, (IndexBuild Build, IndexArtifact[] Artifacts) build) => build.Artifacts
        .Where(a => a.Kind == IndexArtifactKind.Shard).Select(a => new DesiredPlacement { NodeId = node, TenantId = a.TenantId, RepositoryId = a.RepositoryId,
            BuildId = a.BuildId, Kind = a.Kind, Ordinal = a.Ordinal, AssignmentRevision = 1 }).ToArray();

    private static IndexArtifact Shard(Guid tenant, int ordinal, long size, long resident) => new()
        { TenantId = tenant, Kind = IndexArtifactKind.Shard, Ordinal = ordinal, SizeBytes = size, ResidentBytes = resident };

    // Two shards retain 100,002 bytes and one load needs its envelope beside them. A node one byte short of that receives nothing, although
    // its disk holds the shards.
    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    public void A_build_is_placed_only_within_managed_memory(long margin, bool placed)
    {
        var build = Build(1);
        var node = Node("a", 2 * ShardResident + EngineLimits.ShardLoadBytes + margin);
        var plan = Plan(node, new() { TenantId = Tenant, RepositoryId = 1, TargetBuildId = build.Build.BuildId }, [build], []);
        Assert.Equal(placed ? 2 : 0, plan.Desired.Count);
    }

    // A reservation retains its shards' declared resident bytes, whatever their partition, and needs one load envelope while it holds a shard.
    [Fact]
    public void A_reservation_retains_its_shards_resident_bytes_and_one_load_envelope()
    {
        var reservation = NodeCapacity.Shards([Shard(Tenant, 0, 7_000, 3), Shard(Tenant, 0, 5, 9_001), Shard(Other, 1, 1_000_000, 1_000_000)]);
        Assert.Equal(1_009_004m, reservation.ResidentBytes);
        Assert.Equal(EngineLimits.ShardLoadBytes, reservation.EnvelopeBytes);
        Assert.Equal(1_009_004m + 1_000_000m, (reservation + NodeCapacity.Shards([Shard(Tenant, 0, 1, 1_000_000)])).ResidentBytes);
        Assert.Equal(0m, NodeCapacity.Shards([]).EnvelopeBytes);
    }

    // A second tenant's build fits beside the first with room for its shards' resident bytes alone: tenants reserve nothing of their own, and
    // load envelopes do not add up.
    [Fact]
    public void A_second_tenant_needs_only_its_shards_resident_bytes()
    {
        var build = Build(1);
        var usage = NodeCapacity.Shards([Shard(Other, 0, 2 * ShardSize, ShardResident)]) with { NodeId = "a" };
        var needed = usage.ResidentBytes + 2 * ShardResident + EngineLimits.ShardLoadBytes;
        var publication = new RepositoryPublication { TenantId = Tenant, RepositoryId = 1, TargetBuildId = build.Build.BuildId };
        Assert.Empty(Plan(Node("a", needed - 1), publication, [build], [], usage).Desired);
        Assert.Equal(2, Plan(Node("a", needed), publication, [build], [], usage).Desired.Count);
    }

    // A retained build stays desired until its retention ends and reserves its memory: the target is placed beside it only where
    // both fit.
    [Theory]
    [InlineData(6, true)]
    [InlineData(5, false)]
    public void A_retained_build_counts(int shards, bool placed)
    {
        var retained = Build(1); var serving = Build(1); var target = Build(1);
        var node = Node("a", shards * ShardResident + EngineLimits.ShardLoadBytes);
        var existing = Placed("a", retained).Concat(Placed("a", serving)).ToArray();
        var plan = Plan(node, new() { TenantId = Tenant, RepositoryId = 1, RetainedBuildId = retained.Build.BuildId, RetainUntil = Now.AddMinutes(5),
            ServingBuildId = serving.Build.BuildId, TargetBuildId = target.Build.BuildId }, [retained, serving, target], existing);
        Assert.Equal(placed, plan.Desired.Any(p => p.BuildId == target.Build.BuildId));
        Assert.Equal(4, plan.Desired.Count(p => p.BuildId != target.Build.BuildId));
    }
}
