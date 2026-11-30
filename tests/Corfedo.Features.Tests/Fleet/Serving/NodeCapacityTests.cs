using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet;
using Corfedo.Features.Fleet.Reconciliation;

namespace Corfedo.Features.Tests.Fleet.Serving;

// Placement admits a node's memory with the engine's load charges: the resident bytes of every placement and the base slack of each tenant's
// module index, plus the largest load or rebuild envelope, stay within the managed memory the node registered. A tenant's rebuild envelope is
// ModuleIndexBuildBytes + ModuleIndexBaseBytes + the largest partition 0 size + ⌈1.5 × the largest partition 0 resident bytes⌉ among the
// tenant's shards on the node. The plans run on in-memory rows.
public sealed class NodeCapacityTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-18T12:00:00Z");
    private static readonly Guid Tenant = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid Other = Guid.Parse("66666666-7777-4888-9999-000000000000");
    private const long ShardSize = 10_000, ShardResident = 50_001;
    private const decimal Disk = 1L << 40;
    // The rebuild envelope of a tenant whose largest partition 0 is a fixture shard: 1.5 × 50,001 rounds up to 75,002.
    private const decimal Rebuild = EngineLimits.ModuleIndexBuildBytes + EngineLimits.ModuleIndexBaseBytes + ShardSize + 75_002;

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

    // Two shards retain 100,002 bytes and the tenant's module index its base slack; the tenant's rebuild is the largest envelope. A node one
    // byte short of that receives nothing, although its disk holds the shards.
    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    public void A_build_is_placed_only_within_managed_memory(long margin, bool placed)
    {
        var build = Build(1);
        var node = Node("a", 2 * ShardResident + EngineLimits.ModuleIndexBaseBytes + Rebuild + margin);
        var plan = Plan(node, new() { TenantId = Tenant, RepositoryId = 1, TargetBuildId = build.Build.BuildId }, [build], []);
        Assert.Equal(placed ? 2 : 0, plan.Desired.Count);
    }

    // The rebuild envelope takes the largest size and, separately, the largest resident bytes among the tenant's partition 0 shards; other
    // partitions do not count, and a tenant without a partition 0 on the node still reserves the fixed part.
    [Fact]
    public void A_rebuild_envelope_takes_the_largest_of_each_term_over_partition_0_shards()
    {
        var reservation = NodeCapacity.Shards([Shard(Tenant, 0, 7_000, 3), Shard(Tenant, 0, 5, 9_001), Shard(Tenant, 1, 1_000_000, 1_000_000)]);
        Assert.Equal(new LargestPartition { SizeBytes = 7_000, ResidentBytes = 9_001 }, reservation.Tenants[Tenant]);
        Assert.Equal(EngineLimits.ModuleIndexBuildBytes + EngineLimits.ModuleIndexBaseBytes + 7_000 + 13_502m, reservation.EnvelopeBytes);
        Assert.Equal(1_009_004 + EngineLimits.ModuleIndexBaseBytes, reservation.MemoryBytes);
        var later = NodeCapacity.Shards([Shard(Tenant, 1, 10, 10)]);
        Assert.Equal(default, later.Tenants[Tenant]);
        Assert.Equal(EngineLimits.ModuleIndexBuildBytes + EngineLimits.ModuleIndexBaseBytes, (decimal)later.EnvelopeBytes);
        Assert.Equal(new LargestPartition { SizeBytes = 7_000, ResidentBytes = 9_001 }, (later + reservation).Tenants[Tenant]);
    }

    // Each tenant on the node keeps its module index's base slack, while rebuild envelopes do not add up: a build of a second tenant fits
    // beside the first with room for its shards, its base slack and the larger of the two rebuilds.
    [Fact]
    public void Each_tenant_keeps_its_base_slack_and_the_largest_rebuild_counts()
    {
        var build = Build(1);
        var usage = NodeCapacity.Shards([Shard(Other, 0, 2 * ShardSize, ShardResident)]) with { NodeId = "a" };
        Assert.Equal(EngineLimits.ModuleIndexBuildBytes + EngineLimits.ModuleIndexBaseBytes + 2 * ShardSize + 75_002m, usage.EnvelopeBytes);
        var needed = usage.MemoryBytes + 2 * ShardResident + EngineLimits.ModuleIndexBaseBytes + usage.EnvelopeBytes;
        var publication = new RepositoryPublication { TenantId = Tenant, RepositoryId = 1, TargetBuildId = build.Build.BuildId };
        Assert.Empty(Plan(Node("a", needed - 1), publication, [build], [], usage).Desired);
        Assert.Equal(2, Plan(Node("a", needed), publication, [build], [], usage).Desired.Count);
    }

    // A retained build stays desired until its retention ends and reserves its memory: the target is placed beside it only where
    // both fit. The builds of one repository share the tenant's base slack and rebuild.
    [Theory]
    [InlineData(6, true)]
    [InlineData(5, false)]
    public void A_retained_build_counts(int shards, bool placed)
    {
        var retained = Build(1); var serving = Build(1); var target = Build(1);
        var node = Node("a", shards * ShardResident + EngineLimits.ModuleIndexBaseBytes + Rebuild);
        var existing = Placed("a", retained).Concat(Placed("a", serving)).ToArray();
        var plan = Plan(node, new() { TenantId = Tenant, RepositoryId = 1, RetainedBuildId = retained.Build.BuildId, RetainUntil = Now.AddMinutes(5),
            ServingBuildId = serving.Build.BuildId, TargetBuildId = target.Build.BuildId }, [retained, serving, target], existing);
        Assert.Equal(placed, plan.Desired.Any(p => p.BuildId == target.Build.BuildId));
        Assert.Equal(4, plan.Desired.Count(p => p.BuildId != target.Build.BuildId));
    }
}
