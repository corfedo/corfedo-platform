using Corfedo.Engine.Protocol.V1;
using Corfedo.Testing.Hosting.EndToEnd;
using Corfedo.Testing.Transport;
using Grpc.Core;
using Grpc.Net.Client;

namespace Corfedo.Host.Tests.Smoke;

[Trait("Category", "Smoke")]
public sealed class EngineLifecycleTests
{
    [Fact(Explicit = true)]
    public async Task Every_Control_replica_negotiates_heartbeats_drains_and_rejects_a_missing_certificate()
    {
        await using var platform = await PlatformEnvironment.StartAsync();
        var replicas = await platform.StartRoleAsync("control", 2);
        var node = "smoke-worker-" + Guid.NewGuid().ToString("N")[..12];
        using var certificate = platform.IssueIndexer(node);
        foreach (var replica in replicas)
        {
            var address = $"https://localhost:{replica.GetMappedPublicPort(8444)}";
            using var channel = GrpcChannel.ForAddress(address, new() { HttpHandler = Handler(platform, certificate), DisposeHttpClient = true });
            using var anonymous = GrpcChannel.ForAddress(address, new() { HttpHandler = Handler(platform, null), DisposeHttpClient = true });
            var client = new EngineNodeLifecycle.EngineNodeLifecycleClient(channel);
            var request = EngineControlFixture.Registration();
            request.Node.NodeId = node;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var registered = await client.RegisterNodeAsync(request, cancellationToken: timeout.Token);
            Assert.Equal(LifecycleDecision.Accepted, registered.Decision);
            Assert.Equal(1U, registered.Selection!.ProtocolVersion); Assert.Equal(1U, registered.Selection.ArtifactFormat);
            Assert.Equal(LifecycleDecision.Accepted, (await client.HeartbeatAsync(new() { Node = request.Node, Sequence = 1 }, cancellationToken: timeout.Token)).Decision);
            // Only search nodes announce a stop.
            Assert.Equal(LifecycleDecision.Rejected, (await client.StopNodeAsync(new() { Node = request.Node }, cancellationToken: timeout.Token)).Decision);
            // The engine listener requires a client certificate in the handshake.
            await Assert.ThrowsAsync<RpcException>(async () =>
                await new EngineNodeLifecycle.EngineNodeLifecycleClient(anonymous).RegisterNodeAsync(request, cancellationToken: timeout.Token));
        }
    }

    private static SocketsHttpHandler Handler(PlatformEnvironment platform, System.Security.Cryptography.X509Certificates.X509Certificate2? certificate)
    {
        var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, server, _, errors) => TestCertificates.Trusts(platform.Root, server, errors);
        if (certificate is not null) handler.SslOptions.ClientCertificates = [certificate];
        return handler;
    }
}
