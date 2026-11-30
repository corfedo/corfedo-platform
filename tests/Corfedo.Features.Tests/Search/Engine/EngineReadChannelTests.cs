using Corfedo.Testing.Transport;
using System.Collections.Concurrent;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Security;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Tests.Search.Engine;

[Trait("Category", "Integration")]
public sealed class EngineReadChannelTests
{
    private const string NodeId = "transport-fixture";

    // Real HTTP/2 calls share one mutual TLS connection, on which the node sees the Gateway's workload certificate; this controlled endpoint
    // qualifies transport, not Rust content semantics.
    [Fact]
    public async Task Channel_reuses_one_mutual_tls_connection_with_the_gateway_identity()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var certificates = new TestCertificates(); var state = new EngineReadTransportState();
        await using var server = await StartAsync(certificates, state);
        using var channel = new EngineReadChannel(Node(server.Address), credentials, TimeProvider.System, TimeSpan.FromSeconds(2));
        Assert.Equal(DateTimeOffset.MaxValue.UtcTicks, channel.ServerNotAfter.UtcTicks);
        for (var i = 0; i < 2; i++)
        {
            using var call = channel.Content.ListTreeAsync(new(), deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(7UL, Assert.Single((await call.ResponseAsync).Entries).SizeBytes);
        }
        Assert.Equal(2, state.Requests); Assert.Single(state.ConnectionIds);
        Assert.Equal([SpiffeIds.Profile(TestCertificates.TrustDomain, "gateway")], state.Callers.Distinct());
        Assert.True(channel.ServerNotAfter < DateTimeOffset.UtcNow.AddDays(1));
    }

    // A server advertising one concurrent stream causes the reusable channel to open another HTTP/2 connection; application permits still bound dispatch separately.
    [Fact]
    public async Task Concurrent_calls_respect_the_advertised_stream_limit_without_serializing_all_work()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var certificates = new TestCertificates(); var state = new EngineReadTransportState();
        await using var server = await StartAsync(certificates, state, streams: 1);
        using var channel = new EngineReadChannel(Node(server.Address), credentials, TimeProvider.System, TimeSpan.FromSeconds(2));
        using var first = channel.Content.ListTreeAsync(new() { Scope = new() { TenantId = EngineGuid.ToBytes(EngineReadTransportState.Held) } }, deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        await state.First.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        using var second = channel.Content.ListTreeAsync(new() { Scope = new() { TenantId = EngineGuid.ToBytes(EngineReadTransportState.Held) } }, deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        await state.Second.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(2, state.ConnectionIds.Count);
        state.Release.TrySetResult(); await Task.WhenAll(first.ResponseAsync, second.ResponseAsync);
    }

    // The Gateway accepts only the routed node's own search identity under its CA bundle, issued at or after the node's revocation: another
    // node's ID, an indexer ID, a platform profile ID, another CA and a certificate issued before RevokedBefore are refused at the handshake.
    [Theory]
    [InlineData("other-node")] [InlineData("indexer")] [InlineData("profile")] [InlineData("other-ca")] [InlineData("revoked")]
    public async Task Tls_refuses_a_server_that_is_not_the_routed_node(string server)
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var certificates = new TestCertificates(); using var other = new TestCertificates(freshAuthority: true); var state = new EngineReadTransportState();
        var issuedBefore = DateTimeOffset.UtcNow.AddMinutes(-10);
        using var certificate = server switch
        {
            "other-node" => certificates.IssueEngine("search", "other-node"),
            "indexer" => certificates.IssueEngine("indexer", NodeId),
            "profile" => certificates.IssueProfile("gateway"),
            "other-ca" => other.IssueEngine("search", NodeId, issuer: other.Root),
            _ => certificates.IssueEngine("search", NodeId, notBefore: issuedBefore)
        };
        await using var host = await StartAsync(certificates, state, certificate: certificate);
        var node = Node(host.Address) with { RevokedBefore = server == "revoked" ? issuedBefore.AddMinutes(5) : null };
        using var channel = new EngineReadChannel(node, credentials, TimeProvider.System, TimeSpan.FromSeconds(2));
        using var call = channel.Content.ListTreeAsync(new(), deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: TestContext.Current.CancellationToken);
        var rejected = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        // The pinned .NET client reports TLS handshake rejection as Internal; require the authentication cause and zero delivered requests.
        Assert.Equal(StatusCode.Internal, rejected.StatusCode);
        Assert.IsType<AuthenticationException>(Assert.IsType<HttpRequestException>(rejected.Status.DebugException).InnerException);
        Assert.Equal(0, state.Requests);
    }

    // Caller cancellation aborts the active RPC; the same channel remains usable for a subsequent bounded call.
    [Fact]
    public async Task Cancellation_does_not_dispose_the_shared_channel()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var certificates = new TestCertificates(); var state = new EngineReadTransportState();
        await using var server = await StartAsync(certificates, state);
        using var channel = new EngineReadChannel(Node(server.Address), credentials, TimeProvider.System, TimeSpan.FromSeconds(2));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var first = channel.Content.ListTreeAsync(new() { Scope = new() { TenantId = EngineGuid.ToBytes(EngineReadTransportState.Held) } }, cancellationToken: cancellation.Token);
        await state.First.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); cancellation.Cancel();
        Assert.Equal(StatusCode.Cancelled, (await Assert.ThrowsAsync<RpcException>(() => first.ResponseAsync)).StatusCode);
        using var next = channel.Content.ListTreeAsync(new(), deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(7UL, Assert.Single((await next.ResponseAsync).Entries).SizeBytes);
    }

    // HTTP redirects are not followed, so another endpoint receives no request.
    [Fact]
    public async Task Redirects_are_not_followed()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var certificates = new TestCertificates(); var received = 0;
        await using var destination = await TestSearchNodes.StartAsync(certificates, NodeId, _ => { }, app => app.Run(_ => { Interlocked.Increment(ref received); return Task.CompletedTask; }));
        await using var redirect = await TestSearchNodes.StartAsync(certificates, NodeId, _ => { }, app => app.Run(context =>
        { context.Response.Redirect(destination.Address.AbsoluteUri, permanent: true, preserveMethod: true); return Task.CompletedTask; }));
        using var channel = new EngineReadChannel(Node(redirect.Address), credentials, TimeProvider.System, TimeSpan.FromSeconds(2));
        using var call = channel.Content.ListTreeAsync(new(), deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync); Assert.Equal(0, received);
    }

    // Generated protobuf transport accepts a message above 2 MiB but rejects either direction above 4 MiB; these are wire fixtures, not valid engine search scopes.
    [Fact]
    public async Task Both_transport_directions_enforce_the_published_four_mib_message_ceiling()
    {
        using var files = new ProfileFiles(); using var credentials = files.Credentials("gateway");
        using var certificates = new TestCertificates(); var state = new EngineReadTransportState();
        await using var server = await StartAsync(certificates, state);
        using var channel = new EngineReadChannel(Node(server.Address), credentials, TimeProvider.System, TimeSpan.FromSeconds(2));
        using var fits = channel.Content.ListTreeAsync(new() { Scope = new() { TenantId = ByteString.CopyFrom(new byte[2 * 1024 * 1024]) } }, deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(7UL, Assert.Single((await fits.ResponseAsync).Entries).SizeBytes); Assert.Equal(1, state.Requests);
        using var tooLarge = channel.Content.ListTreeAsync(new() { Scope = new() { TenantId = ByteString.CopyFrom(new byte[4 * 1024 * 1024]) } }, deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(StatusCode.ResourceExhausted, (await Assert.ThrowsAsync<RpcException>(() => tooLarge.ResponseAsync)).StatusCode);
        Assert.Equal(1, state.Requests);
        using var response = channel.Content.ReadFileAsync(new(), deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(StatusCode.ResourceExhausted, (await Assert.ThrowsAsync<RpcException>(() => response.ResponseAsync)).StatusCode);
    }

    private static EngineReadNode Node(Uri address) => new()
        { NodeId = NodeId, Incarnation = Guid.NewGuid(), AuthorityRevision = 1, Endpoint = address.AbsoluteUri, RevokedBefore = null };
    private static Task<HttpsTestServer> StartAsync(TestCertificates certificates, EngineReadTransportState state, int streams = 100,
        X509Certificate2? certificate = null) =>
        TestSearchNodes.StartAsync(certificates, NodeId, builder =>
        {
            builder.Services.AddSingleton(state);
            builder.WebHost.ConfigureKestrel(options => options.Limits.Http2.MaxStreamsPerConnection = streams);
        }, app => app.MapGrpcService<EngineReadTransportEndpoint>(), certificate);
}

public sealed class EngineReadTransportState
{
    public static readonly Guid Held = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    public int Requests;
    public ConcurrentDictionary<string, byte> ConnectionIds { get; } = new();
    public ConcurrentQueue<string> Callers { get; } = new();
    public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class EngineReadTransportEndpoint(EngineReadTransportState state) : EngineContent.EngineContentBase
{
    public override Task<ReadFileResponse> ReadFile(ReadFileRequest request, ServerCallContext context) =>
        Task.FromResult(new ReadFileResponse { Content = ByteString.CopyFrom(new byte[4 * 1024 * 1024]) });

    public override async Task<ListTreeResponse> ListTree(ListTreeRequest request, ServerCallContext context)
    {
        var count = Interlocked.Increment(ref state.Requests);
        var http = context.GetHttpContext();
        state.ConnectionIds.TryAdd(http.Connection.Id, 0);
        state.Callers.Enqueue(Assert.Single(WorkloadCertificates.UriNames(http.Connection.ClientCertificate!)));
        if (count == 1) state.First.TrySetResult(); if (count == 2) state.Second.TrySetResult();
        if (request.Scope?.TenantId == EngineGuid.ToBytes(EngineReadTransportState.Held)) await state.Release.Task.WaitAsync(context.CancellationToken);
        return new() { Entries = { new TreeEntry { Path = "seven", SizeBytes = 7 } } };
    }
}
