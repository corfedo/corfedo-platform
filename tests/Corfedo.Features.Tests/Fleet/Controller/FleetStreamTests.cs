using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Controller;

// A node's set travels as assignment parts, and its readiness as one client stream of parts that Control merges and observes once.
public sealed class FleetStreamTests
{
    private static SearchPlacement Shard(int i) => new()
    {
        Artifact = new()
        {
            ArtifactId = EngineGuid.ToBytes(Guid.NewGuid()), Kind = ArtifactKind.Shard, FormatVersion = 1, Sha256 = ByteString.CopyFrom(new byte[32]), SizeBytes = 1 << 20,
            Content = new() { TenantId = EngineGuid.ToBytes(Guid.NewGuid()), RepositoryId = (ulong)i, Build = new() { BuildId = EngineGuid.ToBytes(Guid.NewGuid()), Attempt = 1 },
                SourceRevision = new string('a', 40) },
            Partition = new() { Ordinal = 0, Count = 1 },
            Location = new() { Backend = "shared", Key = $"attempts/{Guid.NewGuid()}/{i}/{Guid.NewGuid()}/1/{Guid.NewGuid():N}/{Guid.NewGuid()}.corfedo" }
        },
        AssignmentRevision = long.MaxValue
    };

    // 13,000 shard entries: five parts of at most PartBytes that assemble to the set in order.
    [Fact]
    public void A_set_is_cut_into_parts_that_assemble_in_order()
    {
        var snapshot = new AssignmentSnapshot { Node = new() { NodeId = "search", Incarnation = EngineGuid.ToBytes(Guid.NewGuid()) }, SnapshotRevision = long.MaxValue };
        snapshot.Search.Add(Enumerable.Range(1, 13_000).Select(Shard));
        Assert.All(snapshot.Search, x => Assert.InRange(NodeAssignments.FramedSize(x), 1, EngineLimits.MaxEntryBytes));
        var parts = NodeAssignments.Parts(snapshot);
        Assert.Equal(5, parts.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            Assert.Equal(((uint)i, 5u), (parts[i].Part, parts[i].PartCount));
            Assert.Equal((snapshot.Node, snapshot.SnapshotRevision), (parts[i].Node, parts[i].SnapshotRevision));
            Assert.InRange(parts[i].CalculateSize(), 1, EngineLimits.PartBytes);
        }
        Assert.Equal(snapshot.Search, parts.SelectMany(x => x.Search));
        var empty = Assert.Single(NodeAssignments.Parts(new AssignmentSnapshot { Node = snapshot.Node, SnapshotRevision = 3 }));
        Assert.Equal((0u, 1u), (empty.Part, empty.PartCount));
    }

    private static async Task<(ServingFixture F, RegisterNodeRequest Node, AssignmentSnapshot Snapshot)> AssignedAsync()
    {
        var f = await ServingFixture.CreateAsync(TestOperations.Register);
        try
        {
            var node = await f.RegisterSearchAsync(assignments: 16384); var build = await f.AcceptAsync(); await f.ReconcileAsync(build);
            var snapshot = await f.SnapshotAsync(node); Assert.Equal(2, snapshot.Search.Count);
            return (f, node, snapshot);
        }
        catch { await f.DisposeAsync(); throw; }
    }
    private static async Task<(long Generation, long? Revision)> WatermarkAsync(ServingFixture f)
    {
        await using var db = f.Forge.Identity.SystemDb();
        var manifest = await db.NodeManifests.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        return (manifest.ReadinessGeneration, manifest.ReadinessRevision);
    }
    private static async Task<ReportReadinessResponse> SendAsync(ServingFixture f, RegisterNodeRequest node, IEnumerable<ReadinessPart> parts)
    {
        using var call = f.Client.ReportReadiness(f.Headers(node.Node.NodeId), cancellationToken: TestContext.Current.CancellationToken);
        foreach (var part in parts) await call.RequestStream.WriteAsync(part, TestContext.Current.CancellationToken);
        await call.RequestStream.CompleteAsync();
        return await call.ResponseAsync;
    }
    private static ReadinessPart Part(ReportReadinessRequest report) => new() { Node = report.Node, SnapshotRevision = report.SnapshotRevision };

    // One entry per part: the merged report sets the watermark and takes one readiness generation.
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Readiness_parts_of_one_stream_are_observed_once()
    {
        var (f, node, snapshot) = await AssignedAsync(); await using var _ = f;
        var report = ServingFixture.Ready(snapshot); var (before, _) = await WatermarkAsync(f);
        var response = await SendAsync(f, node, report.Artifacts.Select(a => { var part = Part(report); part.Artifacts.Add(a); return part; }));
        Assert.True(response.IncarnationAccepted);
        Assert.Equal((before + 1, (long)snapshot.SnapshotRevision), await WatermarkAsync(f));
        Assert.Equal((ulong)(before + 1), response.ReadinessGeneration);
    }

    // A later part that names another node or revision, or repeats the refusal, rejects the whole report.
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("node")][InlineData("revision")][InlineData("refusal")]
    public async Task Parts_of_another_node_or_revision_reject_the_report(string fault)
    {
        var (f, node, snapshot) = await AssignedAsync(); await using var _ = f;
        var report = ServingFixture.Ready(snapshot); var before = await WatermarkAsync(f);
        var first = Part(report); first.Artifacts.Add(report.Artifacts[0]);
        var second = Part(report); second.Artifacts.Add(report.Artifacts[1]);
        switch (fault)
        {
            case "node": second.Node = new() { NodeId = "dev-search-2", Incarnation = node.Node.Incarnation }; break;
            case "revision": second.SnapshotRevision--; break;
            case "refusal": second.Refusal = new() { SnapshotRevision = second.SnapshotRevision + 1, Diagnostic = new() { Code = "invalid-assignment", Message = "invalid assignment" } }; break;
        }
        var error = await Assert.ThrowsAsync<RpcException>(() => SendAsync(f, node, [first, second]));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Equal(before, await WatermarkAsync(f));
    }

    // The count bounds a report's bytes: more artifact entries than any node accepts reject the report.
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Reports_over_the_count_bound_are_rejected()
    {
        var (f, node, snapshot) = await AssignedAsync(); await using var _ = f;
        var report = ServingFixture.Ready(snapshot); var before = await WatermarkAsync(f);
        report.Artifacts.Add(Enumerable.Range(0, EngineLimits.MaxNodeAssignments - 1).Select(_ => new ArtifactReadiness
            { ArtifactId = EngineGuid.ToBytes(Guid.NewGuid()), State = PlacementState.Loading }));
        var error = await Assert.ThrowsAsync<RpcException>(() => f.Client.ReportReadinessAsync(report, f.Headers(node.Node.NodeId), TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Equal(before, await WatermarkAsync(f));
    }

    // A stream that ends without completing observes nothing; the next complete report takes exactly one generation.
    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_stream_cut_early_changes_nothing()
    {
        var (f, node, snapshot) = await AssignedAsync(); await using var _ = f;
        var report = ServingFixture.Ready(snapshot); var (before, _) = await WatermarkAsync(f);
        using (var cut = new CancellationTokenSource())
        {
            using var call = f.Client.ReportReadiness(f.Headers(node.Node.NodeId), cancellationToken: cut.Token);
            var first = Part(report); first.Artifacts.Add(report.Artifacts[0]);
            await call.RequestStream.WriteAsync(first, TestContext.Current.CancellationToken);
            await cut.CancelAsync();
            await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        }
        Assert.Equal((before, (long?)null), await WatermarkAsync(f));
        Assert.Equal((ulong)(before + 1), (await f.Client.ReportReadinessAsync(report, f.Headers(node.Node.NodeId), TestContext.Current.CancellationToken)).ReadinessGeneration);
    }
}
