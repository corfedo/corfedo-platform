using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.State;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Time;
using Corfedo.Testing.Transport;
using Grpc.Core;
using Grpc.Health.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Tests.Search.Routing;

[Trait("Category", "Integration")]
public sealed class GatewayEngineConnectionTests
{
    // Repeated qualified use shares a channel; an ordinary authority change of the same incarnation keeps it.
    [Fact]
    public void One_incarnation_shares_one_channel()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var pool = Pool(credentials);
        var node = Node("read-node");
        using var first = pool.Get(node); using var second = pool.Get(node);
        using var renewed = pool.Get(node with { AuthorityRevision = node.AuthorityRevision + 1 });
        Assert.Same(first.Channel, second.Channel); Assert.Same(first.Channel, renewed.Channel);
    }

    // A new incarnation, endpoint or revocation watermark opens a new channel; an older capture cannot replace the current one.
    [Fact]
    public void A_changed_node_opens_a_new_channel_and_an_older_capture_is_refused()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var pool = Pool(credentials);
        var original = Node("changing-node");
        using var first = pool.Get(original);
        var restarted = original with { Incarnation = Guid.NewGuid(), AuthorityRevision = 2 };
        using var second = pool.Get(restarted);
        Assert.NotSame(first.Channel, second.Channel);
        Assert.Equal(FailureCode.Unavailable, Assert.Throws<OperationFailure>(() => pool.Get(original)).Code);
        var revoked = restarted with { AuthorityRevision = 3, RevokedBefore = DateTimeOffset.UtcNow };
        using var third = pool.Get(revoked);
        Assert.NotSame(second.Channel, third.Channel);
        using var moved = pool.Get(revoked with { AuthorityRevision = 4, Endpoint = "https://moved.example:8443/" });
        Assert.NotSame(third.Channel, moved.Channel);
        using var current = pool.Get(revoked with { AuthorityRevision = 4, Endpoint = "https://moved.example:8443/" });
        Assert.Same(moved.Channel, current.Channel);
    }

    // A new workload identity or a CA leaving the bundle retires every channel; a CA added to the bundle does not.
    [Fact]
    public async Task Gateway_identity_and_trust_changes_retire_channels()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var pool = Pool(credentials);
        var node = Node("renewed-node");
        EngineReadChannel channel;
        using (var first = pool.Get(node)) channel = first.Channel;
        using var certificates = new TestCertificates(); using var other = new TestCertificates(freshAuthority: true);
        var bundle = Path.Combine(files.Directory, "root.crt");
        await File.WriteAllTextAsync(bundle, certificates.Root.ExportCertificatePem() + "\n" + other.Root.ExportCertificatePem() + "\n", TestContext.Current.CancellationToken);
        credentials.Poll();
        using (var added = pool.Get(node)) Assert.Same(channel, added.Channel);
        using var renewed = certificates.IssueProfile("gateway");
        TestCertificates.WritePem(renewed, Path.Combine(files.Directory, "workload-gateway.crt"), Path.Combine(files.Directory, "workload-gateway.key"));
        credentials.Poll();
        using (var identity = pool.Get(node)) { Assert.NotSame(channel, identity.Channel); channel = identity.Channel; }
        await File.WriteAllTextAsync(bundle, certificates.Root.ExportCertificatePem(), TestContext.Current.CancellationToken);
        credentials.Poll();
        using var removed = pool.Get(node); Assert.NotSame(channel, removed.Channel);
    }

    // A channel is retired at the expiry of the server certificate it accepted.
    [Fact]
    public async Task A_channel_is_retired_when_the_server_certificate_expires()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var certificates = new TestCertificates(); var health = new HealthEndpoint();
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        using var certificate = certificates.IssueEngine("search", "expiring-node", notAfter: expires);
        await using var server = await TestSearchNodes.StartAsync(certificates, "expiring-node", builder => builder.Services.AddSingleton(health),
            app => app.MapGrpcService<HealthEndpoint>(), certificate);
        var time = new TestTimeProvider();
        using var pool = new EngineConnections(credentials, time, new());
        var node = Node("expiring-node", server.Address.AbsoluteUri);
        await pool.WarmAsync(node, TestContext.Current.CancellationToken);
        EngineReadChannel channel;
        using (var warm = pool.Get(node)) { channel = warm.Channel; Assert.Equal(expires.UtcTicks / TimeSpan.TicksPerSecond, channel.ServerNotAfter.UtcTicks / TimeSpan.TicksPerSecond); }
        time.Advance(expires.AddSeconds(1) - time.GetUtcNow());
        using var renewed = pool.Get(node); Assert.NotSame(channel, renewed.Channel);
    }

    // The cache counts leased channels, refuses excess channels, then evicts an unused channel instead of disposing one that is still leased.
    [Fact]
    public void Connection_pressure_preserves_leases_and_recovers_after_release()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var pool = Pool(credentials, maximum: 1);
        var a = Node("a"); var b = Node("b");
        var first = pool.Get(a);
        Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() => pool.Get(b)).Code);
        first.Dispose(); first.Dispose();
        using (var second = pool.Get(b)) Assert.NotSame(first.Channel, second.Channel);
        using var refreshed = pool.Get(a); Assert.NotSame(first.Channel, refreshed.Channel);
    }

    // A routable node is warmed once with a health check over mutual TLS; the next search lease reuses that channel.
    [Fact]
    public async Task Warmup_opens_the_channel_that_the_next_lease_reuses()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var certificates = new TestCertificates(); var health = new HealthEndpoint();
        await using var server = await TestSearchNodes.StartAsync(certificates, "warm-node", builder => builder.Services.AddSingleton(health),
            app => app.MapGrpcService<HealthEndpoint>());
        var node = Node("warm-node", server.Address.AbsoluteUri); var logger = new WarmupLogger();
        using var pool = Pool(credentials);
        new EngineWarmup(Nodes(), pool, new Lifetime(), logger).Warm(Routable(node));
        await Eventual.UntilAsync(() => Task.FromResult(Volatile.Read(ref health.Checks) == 1), "engine warm-up health check");
        using var lease = pool.Get(node);
        Assert.True(lease.Channel.ServerNotAfter < DateTimeOffset.MaxValue);
        Assert.Empty(logger.Warnings);
        Assert.Equal(Corfedo.Engine.Protocol.V1.EngineQuery.Descriptor.FullName, health.Service);
    }

    // An unreachable node fails EngineConnections.WarmAsync; the subscriber only logs it, and host shutdown cancels a warm-up without a log.
    [Fact]
    public async Task Failed_warmup_is_logged_and_shutdown_cancels_quietly()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        var node = Node("cold-node", "https://localhost:1/"); var stopping = Node("stopping-node", "https://localhost:1/");
        var logger = new WarmupLogger(); var lifetime = new Lifetime();
        using var pool = Pool(credentials);
        await Assert.ThrowsAsync<RpcException>(() => pool.WarmAsync(node, TestContext.Current.CancellationToken));
        var warmup = new EngineWarmup(Nodes(), pool, lifetime, logger);
        warmup.Warm(Routable(node));
        await Eventual.UntilAsync(() => Task.FromResult(logger.Warnings.Count == 1), "engine warm-up failure log");
        lifetime.Stopping.Cancel();
        warmup.Warm(Routable(node, stopping));
        Assert.Single(logger.Warnings);
    }

    private static EngineConnections Pool(WorkloadCredentials credentials, int maximum = 256) =>
        new(credentials, TimeProvider.System, new() { MaximumConnections = maximum });
    private static EngineReadNode Node(string id, string endpoint = "https://search.example:8443/") =>
        new() { NodeId = id, Incarnation = Guid.NewGuid(), AuthorityRevision = 1, Endpoint = endpoint, RevokedBefore = null };
    private static NodeAuthority[] Routable(params EngineReadNode[] nodes) =>
        [.. nodes.Select(x => new NodeAuthority { NodeId = x.NodeId, Incarnation = x.Incarnation, AuthorityRevision = x.AuthorityRevision,
            Endpoint = x.Endpoint, Role = EngineNodeRole.Search, State = EngineNodeState.Active, ReadinessIncarnation = x.Incarnation,
            RevokedBefore = x.RevokedBefore, Routable = true })];
    // Warm-up receives the nodes directly; the store is never loaded.
    private static NodeStore Nodes() => new(null!, new(), Microsoft.Extensions.Logging.Abstractions.NullLogger<NodeStore>.Instance);
    private sealed class HealthEndpoint : Health.HealthBase
    {
        public int Checks;
        public string? Service;
        public override Task<HealthCheckResponse> Check(HealthCheckRequest request, ServerCallContext context)
        {
            Service = request.Service; Interlocked.Increment(ref Checks);
            return Task.FromResult(new HealthCheckResponse { Status = HealthCheckResponse.Types.ServingStatus.Serving });
        }
    }
    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationTokenSource Stopping { get; } = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => Stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopping.Cancel();
    }
    private sealed class WarmupLogger : ILogger<EngineWarmup>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _warnings = new();
        public IReadOnlyCollection<string> Warnings => _warnings;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { if (logLevel >= LogLevel.Warning) _warnings.Enqueue(formatter(state, exception)); }
    }
}
