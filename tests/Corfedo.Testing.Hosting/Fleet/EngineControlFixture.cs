using System.Security.Cryptography.X509Certificates;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Composition;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Indexing.Composition;
using Corfedo.Features.Indexing.Recovery;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Time;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Corfedo.Work;
using Corfedo.Work.Testing;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Testing.Storage;
using EngineArtifactSettings = Corfedo.Testing.Application.Engine.EngineArtifactSettings;

namespace Corfedo.Testing.Hosting.Fleet;

/// <summary>
/// Control's operations and engine listener, composed as a slice within the <c>control</c> profile (<see cref="Components"/>): the fleet loops
/// (<see cref="FleetHealth"/>) and the indexing loops (<see cref="IndexingRecovery"/>) run only where a test asks for them, so the others drive
/// those steps themselves. Expired build leases are always settled, since the build lease source is registered where builds are claimed. The engine listener serves on a loopback port that each start binds. The process's clock is <see cref="Clock"/>
/// unless the test supplies one, and its product secret key is the identity fixture's engine key unless the test's files activate another.
/// </summary>
public sealed class EngineControlFixture : IAsyncDisposable
{
    private readonly ProfileFiles _files;
    private readonly string? _containerHost;
    private WebApplication? _app;
    private bool _ownsIdentity;
    private Action<IHostApplicationBuilder>? _operations;
    private Action<IHostApplicationBuilder>? _configure;
    private IReadOnlyDictionary<string, string?>? _configuration;
    private IInterceptor? _interceptor;
    private string? _observed;
    private string? _runtime;
    private TimeProvider? _time;
    private bool _fleet;
    private bool _recovery;
    private bool _consume;
    private TimeSpan? _workPolling;
    private bool _otherListener;
    /// <summary>The artifact namespace, by default the database's storage root (<see cref="PostgresDatabase.StorageRoot"/>).</summary>
    public EngineArtifactFixture Artifacts { get; private set; } = null!;
    private EngineControlFixture(string? containerHost)
    {
        _containerHost = containerHost;
        _files = new ProfileFiles(serverDnsName: containerHost);
    }
    /// <summary>The engine listener's address on loopback; each start binds a port of its own.</summary>
    public Uri Address { get; private set; } = null!;

    /// <summary>
    /// Restarts the process with a test-owned HTTPS listener beside the engine listener, whose connections carry no engine listener marker, and
    /// sends <see cref="Channel"/>'s calls to it.
    /// </summary>
    public async Task UseOtherListenerAsync()
    {
        _otherListener = true;
        await RestartAsync();
    }
    public string RootCertificate => _files.RootCertificate;
    public IdentityFixture Identity { get; private set; } = null!;
    public GrpcChannel Channel { get; private set; } = null!;
    public EngineNodeLifecycle.EngineNodeLifecycleClient Client => new(Channel);
    public IServiceProvider Services => _app!.Services;
    public OperationInvoker Destination => Services.GetRequiredService<OperationInvoker>();
    public TestTimeProvider Clock { get; } = new();
    /// <summary>The node identities <see cref="Channel"/>'s calls present (<see cref="Headers(NodeRole)"/>).</summary>
    public EngineNodeIdentities Nodes { get; private set; } = null!;
    /// <summary>The headers that send a call as the role's fixture node, <c>dev-indexer</c> or <c>dev-search</c>.</summary>
    public Metadata Headers(NodeRole role = NodeRole.Indexer) => EngineNodeIdentities.Headers(role == NodeRole.Indexer ? "dev-indexer" : "dev-search", role);
    /// <summary>The headers that send a call as <paramref name="nodeId"/>.</summary>
    public Metadata Headers(string nodeId, NodeRole role) => EngineNodeIdentities.Headers(nodeId, role);
    // Fixture setup needs an assignment; a busy process ingress gate is an expected retry response.
    public async Task<ClaimBuildsResponse> ClaimUntilAssignedAsync(ClaimBuildsRequest request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var client = new BuildCoordinator.BuildCoordinatorClient(Channel);
        while (true)
        {
            var result = await client.ClaimBuildsAsync(request, Headers(), cancellationToken: timeout.Token);
            if (result.Assignments.Count != 0) return result;
            await Task.Delay(25, timeout.Token);
        }
    }
    /// <summary>The release fixture nodes advertise; compatibility does not depend on it.</summary>
    public const string Release = "0.2.0-fixture";
    public static RegisterNodeRequest Registration(NodeRole role = NodeRole.Indexer)
    {
        var request = new RegisterNodeRequest { Node = new() { NodeId = role == NodeRole.Indexer ? "dev-indexer" : "dev-search", Incarnation = EngineGuid.ToBytes(Guid.NewGuid()) },
            Role = role, EngineRelease = Release, SupportedProtocolVersions = { 1U }, SupportedArtifactFormats = { 1 }, StorageBackends = { "shared" } };
        if (role == NodeRole.Indexer) request.Indexer = new() { Slots = 2, MaxBuildMemoryBytes = 1024 * 1024 * 1024,
            OutputRevision = EngineCompatibility.OutputRevision };
        else { request.AdvertisedEndpoint = "https://search.example:8443"; request.Search = new() { ManagedMemoryBytes = 1024 * 1024 * 1024, MaxDiskBytes = 64 * 1024, MaxConcurrentLoads = 2, MaxAssignments = 4096, MaxArtifactBytes = 256 * 1024 * 1024,
            MinOutputRevision = EngineCompatibility.MinimumOutputRevision }; }
        return request;
    }

    /// <summary>
    /// Starts Control over <paramref name="identity"/>'s database, or a database of its own. <paramref name="operations"/> adds the test assembly's
    /// operations; <paramref name="interceptor"/> intercepts the product context; <paramref name="configure"/> replaces externals or adds
    /// test-owned services; <paramref name="files"/> changes the files the process reads; <paramref name="configuration"/> adds or changes
    /// settings values. <paramref name="runtime"/> is the runtime credential, by default a new one; <paramref name="observed"/> is instead an
    /// unpooled observed runtime connection (<see cref="Corfedo.Testing.Hosting.Sources.ForgeSessionObservation"/>), on which the product context's
    /// sessions open and whose closed sessions Control awaits, so that a test counts the sessions an operation holds.
    /// <paramref name="fleet"/> runs the fleet loops on a policy that reconciles and checks health within seconds; <paramref name="recovery"/>
    /// runs the indexing loops. <paramref name="consume"/>, by default where the fleet loops run, consumes the fleet and indexing events.
    /// <paramref name="workPolling"/> shortens Corfedo Work's polling interval for tests that age a held lease, whose shortened expiry the expiry
    /// pass learns only at its next read, up to the polling interval later. <paramref name="artifactRoot"/> replaces the database's storage root
    /// as the namespace that the storage claim names, for a root another process must reach, such as a container's mount.
    /// </summary>
    public static async Task<EngineControlFixture> CreateAsync(Action<IHostApplicationBuilder>? operations = null, IInterceptor? interceptor = null,
        IdentityFixture? identity = null, Action<IHostApplicationBuilder>? configure = null, string? runtime = null, string? artifactRoot = null,
        TimeProvider? time = null, bool fleet = false, EngineArtifactStorageOptions? artifactStorage = null, string? containerHost = null,
        bool recovery = false, Action<ProfileFiles>? files = null, IReadOnlyDictionary<string, string?>? configuration = null, bool? consume = null,
        TimeSpan? workPolling = null, string? observed = null)
    {
        if (runtime is not null && observed is not null) throw new ArgumentException("A Control fixture uses either a runtime or an observed connection.");
        var fixture = new EngineControlFixture(containerHost)
        {
            _ownsIdentity = identity is null, _operations = operations, _configure = configure, _configuration = configuration, _interceptor = interceptor,
            _runtime = runtime ?? observed, _observed = observed, _time = time, _fleet = fleet, _recovery = recovery, _consume = consume ?? fleet, _workPolling = workPolling
        };
        try
        {
            fixture.Identity = identity ?? await IdentityFixture.CreateAsync();
            fixture.Artifacts = new(artifactRoot ?? fixture.Identity.Database.StorageRoot, artifactStorage);
            fixture._files.ActivateSecretKey(IdentityFixture.EngineKeyId, fixture.Identity.EngineKey);
            files?.Invoke(fixture._files);
            await fixture.InitializeAdmissionAsync();
            await fixture.StartAsync();
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }
    private async Task InitializeAdmissionAsync()
    {
        await using var db = Identity.SystemDb();
        // The installation's storage is this fixture's namespace, also when a later fixture starts Control on the same database; this is not
        // the deployment configuration command.
        await SharedStorageClaims.ActivateAsync(db, Artifacts.Settings.Storage, Artifacts.StorageIdentity);
        var capacity = await db.CompletionCapacities.SingleAsync();
        if (capacity.ConfiguredAt is not null) return;
        // Explicit disposable fixture budget over an empty namespace.
        capacity.BudgetBytes = 8L * 1024 * 1024 * 1024;
        capacity.ConfiguredAt = capacity.MeasuredAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }
    /// <summary>
    /// The caller a direct handler call names: <paramref name="node"/> (by default <c>dev-indexer</c>) with <paramref name="role"/>, by a
    /// certificate issued a minute ago and valid for twelve hours.
    /// </summary>
    public static EngineCaller Caller(NodeIdentity? node = null, NodeRole role = NodeRole.Indexer) => new()
    {
        NodeId = node?.NodeId ?? "dev-indexer", Role = (EngineNodeRole)role, NotBefore = DateTimeOffset.UtcNow.AddMinutes(-1),
        NotAfter = DateTimeOffset.UtcNow.AddHours(12)
    };

    /// <summary>
    /// Adds <paramref name="authority"/> to the process's CA bundle and rereads it, as the 60-second poll would, which starts a new trust
    /// generation.
    /// </summary>
    public void AddAuthority(X509Certificate2 authority)
    {
        File.AppendAllText(Path.Combine(_files.Directory, "root.crt"), "\n" + authority.ExportCertificatePem() + "\n");
        Services.GetRequiredService<WorkloadCredentials>().Poll();
    }

    /// <summary>Revokes <paramref name="nodeId"/> as <c>engine-node revoke</c> does, in a transaction of its own.</summary>
    public async Task<EngineNodeStatus> RevokeAsync(string nodeId)
    {
        await using var scope = Services.CreateAsyncScope();
        await using var db = Identity.SystemDb();
        return await new RevokeEngineNodeHandler(db, new(), scope.ServiceProvider.GetRequiredService<Corfedo.Work.JobOperations>(),
            new Corfedo.Runtime.Audit.AuditLog(TimeProvider.System)).Handle(new() { NodeId = nodeId }, default);
    }

    /// <summary>Drains <paramref name="nodeId"/> as <c>engine-node drain</c> does, in a transaction of its own.</summary>
    public async Task<EngineNodeStatus> DrainAsync(string nodeId)
    {
        await using var scope = Services.CreateAsyncScope();
        await using var db = Identity.SystemDb();
        return await new DrainEngineNodeHandler(db, new(), scope.ServiceProvider.GetRequiredService<Corfedo.Work.JobOperations>(),
            new Corfedo.Runtime.Audit.AuditLog(TimeProvider.System)).Handle(new() { NodeId = nodeId }, default);
    }

    /// <summary>Resumes <paramref name="nodeId"/> as <c>engine-node resume</c> does, in a transaction of its own.</summary>
    public async Task<EngineNodeStatus> ResumeAsync(string nodeId)
    {
        await using var scope = Services.CreateAsyncScope();
        await using var db = Identity.SystemDb();
        return await new ResumeEngineNodeHandler(db, new(), scope.ServiceProvider.GetRequiredService<Corfedo.Work.JobOperations>(),
            new Corfedo.Runtime.Audit.AuditLog(TimeProvider.System)).Handle(new() { NodeId = nodeId }, default);
    }

    /// <summary>Reads <paramref name="nodeId"/>'s status as <c>engine-node status</c> does.</summary>
    public async Task<EngineNodeStatus> StatusAsync(string nodeId)
    {
        await using var db = Identity.SystemDb();
        return await new ReadEngineNodeStatusHandler(db, new()).Handle(new() { NodeId = nodeId }, default);
    }

    /// <summary>
    /// The validation lease source with this process's policy: the registered one where the indexing loops run, since claims in a process must
    /// use the source it registers.
    /// </summary>
    public Corfedo.Work.LeaseSource<AttemptKey> ValidationSource =>
        Services.GetRequiredService<Corfedo.Work.LeaseRegistry>().Sources.OfType<Corfedo.Work.LeaseSourceRegistration<AttemptKey>>().SingleOrDefault()?.Source
        ?? new CompletionValidationSource(Services.GetRequiredService<EngineIndexingOptions>()).Source;

    /// <summary>
    /// The fleet reconcile source with this process's policy: the registered one where the fleet loops run, since Corfedo Work compares sources
    /// by reference, and otherwise the definition the model maps.
    /// </summary>
    public ReconcileSource<FleetRepositoryKey> RepositorySource => Services.GetService<FleetSources>()?.Repositories ?? FleetReconcileSources.Repositories;

    /// <summary>The Corfedo Work fields of the repository's reconciliation record; its times are the database's, read at <see cref="LeaseRecord.ReadAt"/>.</summary>
    public async Task<ReconcileRecord> RepositoryRecordAsync(Guid tenant, long repositoryId) =>
        await Services.GetRequiredService<ReconcileOperations>().ReadAsync(RepositorySource, new() { TenantId = tenant, RepositoryId = repositoryId })
        ?? throw new InvalidOperationException($"Repository {repositoryId} has no reconciliation record.");

    /// <summary>Whether no run holds the record and the latest run started from the latest request.</summary>
    public static bool Settled(ReconcileRecord record) => record.Lease.ExpiresAt is null && record.ClaimedRevision == record.RequestedRevision;

    /// <summary>Moves every time of the record back by <paramref name="by"/>, as if it had passed for the record; a negative span postpones it.</summary>
    public async Task AgeAsync<TKey>(ReconcileSource<TKey> source, TKey key, TimeSpan by) where TKey : notnull =>
        Xunit.Assert.True(await new RecordAgeing(Services.GetRequiredService<IWorkStore>()).AgeAsync(source, key, by));

    /// <summary>Claims up to two due completion validations as this process and validates each, as Control's validation handler does.</summary>
    public async Task ProcessCompletionsAsync(CancellationToken cancellationToken = default)
    {
        var processor = new CompletionValidationHandler(Destination, Artifacts.Storage);
        var claims = await Services.GetRequiredService<Corfedo.Work.LeaseOperations>().ClaimDueAsync(ValidationSource, CompletionValidationSource.Capacity, cancellationToken);
        foreach (var claim in claims) await processor.ProcessAsync(claim.Lease, Guid.ParseExact(claim.Partition!, "D"), cancellationToken);
    }
    /// <summary>Restarts the process, which then runs without the interceptor the fixture was created with.</summary>
    public async Task RestartAsync()
    {
        await StopAsync();
        _interceptor = null;
        await StartAsync();
    }
    public async Task StopAsync()
    {
        Channel?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        _app = null;
    }

    /// <summary>The fleet policy of a fixture that runs the fleet loops: reconciliation and health within seconds.</summary>
    public static FleetPolicy FastFleet { get; } = new()
    {
        Waiting = TimeSpan.FromSeconds(1), SafetySweep = TimeSpan.FromSeconds(1), Claim = TimeSpan.FromSeconds(5)
    };

    /// <summary>
    /// The Control components a slice within the <c>control</c> profile composes: the Control owner host with its indexing and fleet components,
    /// and invocation, with the engine listener when <paramref name="listener"/>, the indexing loops when
    /// <paramref name="recovery"/>, the fleet loops when <paramref name="fleet"/> and the fleet and indexing event consumers when
    /// <paramref name="consume"/>.
    /// </summary>
    public static Action<IRoleBuilder> Components(bool listener = true, bool recovery = false, bool fleet = false, bool consume = false) => root =>
    {
        root.Requires<ControlHost>().Requires<ControlIndexing>().Requires<ControlFleet>().Requires<OperationInvocation>();
        if (listener) root.Requires<EngineListener>();
        if (recovery) root.Requires<IndexingRecovery>();
        if (fleet) root.Requires<FleetHealth>();
        if (consume) root.Requires<ControlFleetConsumer>().Requires<ControlIndexingConsumer>();
    };

    /// <summary>
    /// The values of a Control slice: the profile host values over <paramref name="files"/>, the artifact storage of <paramref name="artifacts"/>,
    /// the fleet policy <paramref name="fleet"/> when given, and <paramref name="configuration"/> on top.
    /// </summary>
    public static Dictionary<string, string?> Configuration(ProfileFiles files, string connection, string? authentication, EngineArtifactSettings artifacts,
        FleetPolicy? fleet = null, IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var values = artifacts.Values();
        if (fleet is not null) foreach (var (key, value) in ProfileHost.Values(fleet)) values[key] = value;
        foreach (var (key, value) in configuration ?? new Dictionary<string, string?>()) values[key] = value;
        return ProfileHost.Configuration(files, Corfedo.Testing.Hosting.Identity.OAuth.OAuthWorld.Hosting, connection, authentication, values);
    }

    private async Task StartAsync()
    {
        _runtime ??= await Identity.Database.CreateRuntimeConnectionAsync();
        var connection = _runtime;
        // Corfedo Work on the configured connection leaves the observed connection's sessions to the product context.
        var unobserved = new Npgsql.NpgsqlConnectionStringBuilder(connection) { ApplicationName = "" }.ConnectionString;
        var values = Configuration(_files, unobserved, null, Artifacts.Settings, _fleet ? FastFleet : null, _configuration);
        values["Kestrel:Endpoints:engine:Url"] = $"https://{(_containerHost is null ? "127.0.0.1" : "0.0.0.0")}:0";
        Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions? other = null;
        var components = Components(recovery: _recovery, fleet: _fleet, consume: _consume);
        if (_workPolling is { } polling)
        {
            var slice = components;
            components = root =>
            {
                slice(root);
                root.Contribute<Corfedo.Runtime.Persistence.Composition.PlatformWork>(work => work.Configure(builder => builder.PollingInterval(polling)));
            };
        }
        if (_otherListener)
        {
            // A test-owned HTTPS endpoint of the slice root beside the engine listener, with the engine listener's certificate.
            values["Kestrel:Endpoints:other:Url"] = "https://127.0.0.1:0";
            values["Kestrel:Endpoints:other:Certificate:Path"] = Path.Combine(_files.Directory, "engine.crt");
            values["Kestrel:Endpoints:other:Certificate:KeyPath"] = Path.Combine(_files.Directory, "engine.key");
            var control = components;
            components = root =>
            {
                control(root);
                root.KestrelEndpoint("other", endpoint =>
                {
                    other = endpoint.ListenOptions;
                    endpoint.ListenOptions.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2;
                });
            };
        }
        _app = ProfileHost.BuildWebSlice("control", components, values, (builder, _) =>
        {
            _operations?.Invoke(builder);
            builder.ReplaceTime(_time ?? Clock);
            // An observed connection is unpooled: the product context's sessions open on it, and closing awaits the backend's removal, so a session
            // released just before a provider call is not counted as held. Otherwise the product context uses the process's pool.
            if (_observed is not null)
                builder.RouteProductDatabase([new ProductSessionRoute(connection), new ProductConnectionProbe(connection, Identity.Database.ConnectionString).Closure,
                    .. _interceptor is null ? Array.Empty<IInterceptor>() : [_interceptor]]);
            else if (_interceptor is not null) builder.InterceptProductDatabase(_interceptor);
            _configure?.Invoke(builder);
        });
        try { await _app.StartAsync(); }
        catch { await _app.DisposeAsync(); _app = null; throw; }
        // Kestrel records the port it bound on the other listener's options.
        int[] others = other is null ? [] : [other.IPEndPoint!.Port];
        Address = _app.ListenerAddress(Uri.UriSchemeHttps, except: others);
        var root = X509Certificate2.CreateFromPem(RootCertificate);
        Nodes = new(root);
        Channel = GrpcChannel.ForAddress(others is [var port] ? new Uri($"https://localhost:{port}") : Address, new GrpcChannelOptions { HttpHandler = Nodes, DisposeHttpClient = true });
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        if (_ownsIdentity && Identity is not null) await Identity.DisposeAsync();
        Artifacts?.Dispose();
        _files.Dispose();
    }
}
