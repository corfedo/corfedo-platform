using Corfedo.Contracts.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Fleet;
using Corfedo.Features.Fleet.Health;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Publication;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Work;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Corfedo.Features.Engine;

namespace Corfedo.Testing.Hosting.Fleet;

public sealed record FleetRepository
{
    public Guid TenantId { get; init; }
    public long RepositoryId { get; init; }
    public Guid TargetBuildId { get; init; }
}

/// <summary>Production acceptance and fleet handlers with fixture artifact bytes; not engine serving qualification.</summary>
public sealed class ServingFixture : IAsyncDisposable
{
    public ForgeTestFixture Forge { get; private set; } = null!;
    public EngineControlFixture Control { get; private set; } = null!;
    private RegisterNodeRequest _worker = null!;
    private bool _consumes;
    private RequestIndexBuildRequest _request = null!;
    public long RepositoryId => _request.RepositoryId;
    // The fixture repository's canonical name.
    public async Task<string> RepositoryNameAsync()
    {
        await using var db = Forge.Identity.SystemDb();
        var repository = await db.Repositories.IgnoreQueryFilters().SingleAsync(x => x.RepositoryId == RepositoryId);
        return Corfedo.Contracts.Search.CodeRepositoryName.Canonical(repository.ForgeOrigin, repository.CurrentName);
    }
    public Guid Tenant => Forge.Identity.Tenant;
    public EngineFleet.EngineFleetClient Client => new(Control.Channel);
    public Metadata Headers(string nodeId) => Control.Headers(nodeId, NodeRole.Search);
    /// <summary>
    /// The Gateway with Control beside it. Control runs the fleet loops when <paramref name="hosted"/>, and then also consumes the fleet and indexing
    /// events unless <paramref name="consumeFleet"/> is false; otherwise the test drives each fleet step itself. <paramref name="observeSessions"/>
    /// observes the Gateway's product sessions (<see cref="ForgeTestFixture.Observation"/>).
    /// </summary>
    public static async Task<ServingFixture> CreateAsync(Action<IServiceCollection, Corfedo.Runtime.Execution.HostedOwners> register, IInterceptor? interceptor = null, bool hosted = false,
        bool consumeFleet = true, IInterceptor? gatewayInterceptor = null, IReadOnlyDictionary<string, string?>? gatewayConfiguration = null,
        Action<Microsoft.Extensions.Hosting.IHostApplicationBuilder>? gatewayOverrides = null, TimeProvider? time = null, bool observeSessions = false)
    {
        var f = new ServingFixture();
        try
        {
            f.Forge = await ForgeTestFixture.CreateAsync(register, gatewayInterceptor, gatewayOverrides, time: time, configuration: gatewayConfiguration,
                observeSessions: observeSessions);
            f._consumes = hosted && consumeFleet;
            f.Control = await EngineControlFixture.CreateAsync(null, interceptor, f.Forge.Identity, f.Forge.ConfigureControl, f.Forge.RuntimeConnectionString, fleet: hosted, consume: f._consumes, files: f.Forge.ControlFiles);
            f._request = await f.Forge.CreateBuildRequestAsync();
            f._worker = EngineControlFixture.Registration();
            await f.Control.Client.RegisterNodeAsync(f._worker, f.Control.Headers());
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }
    /// <summary>Registers a search node; <paramref name="protocolVersions"/> replaces the protocol versions it lists, by default 1 only.</summary>
    public async Task<RegisterNodeRequest> RegisterSearchAsync(string id = "dev-search", ulong diskBytes = 1024 * 1024 * 1024,
        ulong memoryBytes = 1024 * 1024 * 1024, uint assignments = 4096, uint[]? protocolVersions = null)
    {
        var node = EngineControlFixture.Registration(NodeRole.Search); node.Node.NodeId = id;
        if (protocolVersions is not null) { node.SupportedProtocolVersions.Clear(); node.SupportedProtocolVersions.Add(protocolVersions); }
        node.Search.MaxDiskBytes = diskBytes; node.Search.ManagedMemoryBytes = memoryBytes; node.Search.MaxAssignments = assignments;
        Assert.Equal(LifecycleDecision.Accepted, (await Control.Client.RegisterNodeAsync(node, Headers(id))).Decision);
        await SweepAsync();
        return node;
    }
    /// <summary>
    /// Runs one Control health sweep, as <c>NodeHealthSweep</c> does: records the fleet observation and assesses every node's health and
    /// routability. The node-liveness helpers below run one after their change, as Control reassesses a node after each node change.
    /// </summary>
    public async Task SweepAsync()
    {
        var ids = await Control.Destination.InvokeSystemAsync(new ScanNodeHealth(), cancellationToken: default);
        foreach (var id in ids) await Control.Destination.InvokeSystemAsync(new AssessNodeHealth { NodeId = id }, cancellationToken: default);
    }
    public async Task<FleetRepository> AcceptAsync(long? repositoryId = null, int shardCount = 2,
        Func<Corfedo.Engine.Protocol.V1.BuildAssignment, EngineArtifactFixture, Task<ArtifactReference[]>>? shardProducer = null,
        System.Text.Json.Nodes.JsonObject? dependencies = null)
    {
        var request = _request with { RepositoryId = repositoryId ?? RepositoryId, IdempotencyKey = Guid.NewGuid() };
        var build = (await Forge.Gateway(false).InvokeAsync(request, Forge.Identity.Authority)).Build;
        var coordinator = new BuildCoordinator.BuildCoordinatorClient(Control.Channel);
        var response = await Control.ClaimUntilAssignedAsync(new() { Node = _worker.Node, AvailableSlots = 1 });
        var assignment = Assert.Single(response.Assignments);
        var files = Control.Artifacts; files.Content = assignment.Content.Clone(); files.Prefix = assignment.OutputKeyPrefix;
        var shards = shardProducer is null ? files.Shards(shardCount) : await shardProducer(assignment, files);
        dependencies ??= DependencyPayloads.Empty();
        var dependencyStatus = dependencies["files"]!.AsArray().Count == 0 ? "Empty" : "Complete";
        var artifacts = shards.Concat([files.Write(ArtifactKind.Dependencies, payload: dependencies)]).ToList();
        Assert.Equal(CompletionDecision.Received, (await coordinator.CompleteBuildAsync(new() { CompletionId = EngineGuid.ToBytes(Guid.NewGuid()),
            Authority = new() { Node = _worker.Node, Build = assignment.Content.Build },
            Manifest = files.Manifest(artifacts, datasets: true, mutate: json => json["dependencies"] = dependencyStatus) }, Control.Headers())).Decision);
        await Control.ProcessCompletionsAsync();
        // Without Control's subscriptions, the test delivers the acceptance to Fleet's handler, which requests the repository's
        // reconciliation.
        if (!_consumes)
            await new FleetEventHandler(Control.Destination).HandleAsync(new IndexBuildAccepted { TenantId = Tenant, RepositoryId = request.RepositoryId, BuildId = build.BuildId },
                default);
        return new() { TenantId = Tenant, RepositoryId = repositoryId ?? RepositoryId, TargetBuildId = build.BuildId };
    }
    /// <summary>
    /// Requests the repository's reconciliation through Fleet's wake operation, unless <paramref name="request"/> is false, and claims its
    /// record by key for <paramref name="owner"/> (this Control process by default), as Control's dispatcher claims a due record, then
    /// starts the run. Null when the record is not claimable. The run targets <paramref name="build"/>.
    /// </summary>
    public async Task<(Lease<FleetRepositoryKey> Lease, FleetRepositoryRun Run)?> ClaimLeaseAsync(FleetRepository build, bool request = true, OwnerId? owner = null)
    {
        if (request) Assert.True(await Control.Destination.InvokeSystemAsync(new WakeFleetRepository { TenantId = build.TenantId, RepositoryId = build.RepositoryId }));
        if (await ClaimAsync(Control.RepositorySource, new FleetRepositoryKey { TenantId = build.TenantId, RepositoryId = build.RepositoryId }, owner) is not { } claimed) return null;
        var (lease, hold) = claimed;
        var run = await Control.Destination.InvokeSystemAsync(new StartRepositoryReconciliation { TenantId = build.TenantId, RepositoryId = build.RepositoryId,
            Hold = hold });
        return (lease, run with { TargetBuildId = build.TargetBuildId });
    }
    /// <inheritdoc cref="ClaimLeaseAsync(FleetRepository, bool, OwnerId?)"/>
    public async Task<FleetRepositoryRun?> ClaimAsync(FleetRepository build) => (await ClaimLeaseAsync(build))?.Run;
    /// <summary>Completes a repository run, as Control's reconciler does.</summary>
    public async Task CompleteAsync(FleetRepositoryRun run, bool failed = false) =>
        await Control.Destination.InvokeSystemAsync(new CompleteRepositoryReconciliation { Run = run, Failed = failed });
    private async Task<(Lease<TKey> Lease, FleetHold Hold)?> ClaimAsync<TKey>(ReconcileSource<TKey> source, TKey key, OwnerId? owner) where TKey : notnull
    {
        var leases = Control.Services.GetRequiredService<LeaseOperations>();
        return await leases.ClaimAsync(source.Leases, key, owner: owner) is { } claim
            ? (claim.Lease, FleetHold.Of(claim.Lease, leases, Control.Services.GetRequiredService<ReconcileOperations>())) : null;
    }
    /// <summary>Ages every held lease on the tenant's repository records until it ended a second ago, so a claim takes it over.</summary>
    public async Task ExpireLeasesAsync()
    {
        await using var db = Forge.Identity.SystemDb();
        var repositories = await db.RepositoryReconciliations.IgnoreQueryFilters().Where(x => x.TenantId == Tenant).Select(x => x.RepositoryId).ToArrayAsync();
        var keys = repositories.Select(x => new FleetRepositoryKey { TenantId = Tenant, RepositoryId = x });
        var reconciles = Control.Services.GetRequiredService<ReconcileOperations>();
        foreach (var (key, record) in await reconciles.ReadManyAsync(Control.RepositorySource, keys))
            if (record.Lease.ExpiresAt is not null) await ExpireLeaseInAsync(Control.RepositorySource, key, record, TimeSpan.FromSeconds(-1));
    }
    /// <summary>Ages the held lease of the fixture repository's record, so that it ends <paramref name="remaining"/> from now on the database clock.</summary>
    public async Task ExpireLeaseInAsync(TimeSpan remaining) =>
        await ExpireLeaseInAsync(Control.RepositorySource, RepositoryKey, await RepositoryRecordAsync(RepositoryId), remaining);
    private Task ExpireLeaseInAsync<TKey>(ReconcileSource<TKey> source, TKey key, ReconcileRecord record, TimeSpan remaining) where TKey : notnull =>
        Control.AgeAsync(source, key, Assert.NotNull(record.Lease.ExpiresAt) - record.Lease.ReadAt - remaining);
    /// <summary>Whether the lease of the fixture repository's record has ended on the database clock.</summary>
    public async Task<bool> LeaseEndedAsync()
    {
        var record = await RepositoryRecordAsync(RepositoryId);
        return record.Lease.ExpiresAt <= record.Lease.ReadAt;
    }
    private FleetRepositoryKey RepositoryKey => new() { TenantId = Tenant, RepositoryId = RepositoryId };
    /// <summary>The serving policy change over <paramref name="db"/>, which invalidates the fleet's reconcile sources through Control.</summary>
    public ConfigureServingPolicyHandler ServingPolicy(Corfedo.Data.Context.CorfedoDbContext db) =>
        new(db, new Corfedo.Runtime.Audit.AuditLog(TimeProvider.System), Control.Services.GetRequiredService<FleetDemand>());
    /// <inheritdoc cref="EngineControlFixture.RepositoryRecordAsync"/>
    public Task<ReconcileRecord> RepositoryRecordAsync(long repositoryId) => Control.RepositoryRecordAsync(Tenant, repositoryId);
    public Task<bool> ReconcileAsync(FleetRepository build) => EvaluateAsync(build, false);
    public Task<bool> PublishAsync(FleetRepository build) => EvaluateAsync(build, true);
    private async Task<bool> EvaluateAsync(FleetRepository build, bool publish)
    {
        var run = await ClaimAsync(build); if (run is null) return false;
        try
        {
            return publish ? await Control.Destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = run })
                : await Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = run });
        }
        finally { await CompleteAsync(run); }
    }
    public async Task<AssignmentSnapshot> SnapshotAsync(RegisterNodeRequest node) => (await Control.Destination.InvokeSystemAsync(new ReadEngineAssignments { Caller = EngineControlFixture.Caller(node.Node, NodeRole.Search), Node = node.Node }, cancellationToken: default))!;
    public static ReportReadinessRequest Ready(AssignmentSnapshot snapshot) => new()
    {
        Node = snapshot.Node.Clone(), SnapshotRevision = snapshot.SnapshotRevision,
        Artifacts = { snapshot.Search.Select(x => new ArtifactReadiness { ArtifactId = x.Artifact.ArtifactId, AssignmentRevision = x.AssignmentRevision, State = PlacementState.Ready }) }
    };
    /// <summary>Reports readiness and returns the generation Control assigned to the report.</summary>
    public async Task<ulong> ReportAsync(ReportReadinessRequest report)
    {
        var response = await Client.ReportReadinessAsync(report, Headers(report.Node.NodeId));
        Assert.True(response.IncarnationAccepted);
        await SweepAsync();
        return response.ReadinessGeneration;
    }
    public async Task HeartbeatAsync(RegisterNodeRequest node, ulong sequence, ulong readinessGeneration)
    {
        Assert.Equal(LifecycleDecision.Accepted, (await Control.Client.HeartbeatAsync(new HeartbeatRequest { Node = node.Node.Clone(), Sequence = sequence,
            ReadinessGeneration = readinessGeneration }, Headers(node.Node.NodeId))).Decision);
        await SweepAsync();
    }
    /// <summary>Moves the node's readiness watermark past the lease timeout.</summary>
    public async Task ExpireReadinessAsync(RegisterNodeRequest node)
    {
        await using var db = Forge.Identity.SystemDb();
        Assert.Equal(1, await db.NodeManifests.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.LastReadinessAt, DateTimeOffset.UtcNow.AddSeconds(-31))));
        await SweepAsync();
    }
    // Leaves the node room for its current placements plus one shard, so a further build of two or more shards goes to another node.
    public async Task FillNodeAsync(RegisterNodeRequest node)
    {
        await using var db = Forge.Identity.SystemDb();
        var sizes = await (from p in db.DesiredPlacements.IgnoreQueryFilters()
                           join a in db.IndexArtifacts.IgnoreQueryFilters() on new { p.BuildId, p.Kind, p.Ordinal } equals new { a.BuildId, a.Kind, a.Ordinal }
                           where p.NodeId == node.Node.NodeId select new { a.Kind, a.SizeBytes }).ToArrayAsync();
        var capacity = sizes.Sum(x => (decimal)x.SizeBytes) + sizes.Where(x => x.Kind == Corfedo.Data.Entities.Indexing.IndexArtifactKind.Shard).Min(x => x.SizeBytes);
        Assert.Equal(1, await db.EngineNodes.IgnoreQueryFilters().Where(n => n.NodeId == node.Node.NodeId)
            .ExecuteUpdateAsync(u => u.SetProperty(n => n.MaximumDiskBytes, capacity)));
    }
    public async ValueTask DisposeAsync()
    {
        if (Control is not null) await Control.DisposeAsync();
        if (Forge is not null) await Forge.DisposeAsync();
    }
}
