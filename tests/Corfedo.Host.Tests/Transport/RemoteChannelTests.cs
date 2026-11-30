using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Transport;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Balancer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;

namespace Corfedo.Host.Tests.Transport;

/// <summary>
/// <c>dns:///</c> channels to a remote role: mutual TLS against the name of the address, calls balanced over the name's addresses, and calls
/// to an address the name gains while the channel is open.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RemoteChannelTests
{
    private static readonly Method<byte[], byte[]> Probe = new(MethodType.Unary, "corfedo.test.Probe", "Call",
        Marshallers.Create<byte[]>(value => value, value => value), Marshallers.Create<byte[]>(value => value, value => value));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_dns_address_carries_calls_to_the_owner_over_mutual_tls()
    {
        await using var world = await WorkloadWorld.StartAsync(startCaller: false);
        await world.StartCallerAsync(new Dictionary<string, string?>
        {
            [WorkloadSettingKeys.Address(PlatformRole.Gateway)] = $"dns:///localhost:{world.Address.Port}"
        });
        var response = await world.Gateway.InvokeAsync(new EchoRequest { Value = "hello", RequestId = Guid.NewGuid() }, world.Authority, Ct);
        Assert.Equal("hello", response.Value);
    }

    // The channel connects to the addresses of the name, and the certificate must be the name's: one for the name that names no address is
    // accepted, one for the connected address under another name is refused.
    [Fact]
    public async Task A_dns_channel_accepts_a_server_certificate_for_the_name_of_the_address_under_the_bundle()
    {
        using var certificates = new TestCertificates(freshAuthority: true);
        using var others = new TestCertificates(freshAuthority: true);
        using var named = Issue(certificates, names => names.AddDnsName("localhost"));
        using var addressed = Issue(certificates, names =>
        {
            names.AddDnsName("gateway.corfedo.test");
            names.AddIpAddress(IPAddress.Loopback);
            names.AddIpAddress(IPAddress.IPv6Loopback);
        });
        using var untrusted = Issue(others, names => names.AddDnsName("localhost"));
        var identity = SslStreamCertificateContext.Create(certificates.Client, null, offline: true);

        await using (var server = await Server.StartAsync(named))
        {
            using var channel = RemoteChannel.Create(new Uri($"dns:///localhost:{server.Port}"), identity, () => [certificates.Root]);
            await CallAsync(channel);
            Assert.Equal([certificates.Client.Thumbprint], server.Callers);
        }
        foreach (var refused in new[] { addressed, untrusted })
        {
            await using var server = await Server.StartAsync(refused);
            using var channel = RemoteChannel.Create(new Uri($"dns:///localhost:{server.Port}"), identity, () => [certificates.Root]);
            var failure = await Assert.ThrowsAsync<RpcException>(() => CallAsync(channel));
            Assert.IsType<AuthenticationException>(failure.Status.DebugException?.InnerException);
            Assert.Empty(server.Callers);
        }
    }

    [Fact]
    public async Task A_dns_channel_spreads_calls_over_the_addresses_of_the_name()
    {
        using var certificates = new TestCertificates(freshAuthority: true);
        await using var first = await Server.StartAsync(certificates.IssueWorkload("gateway"));
        await using var second = await Server.StartAsync(certificates.IssueWorkload("gateway"));
        using var channel = RemoteChannel.Create(new Uri("dns:///gateway.corfedo.test:8443"), SslStreamCertificateContext.Create(certificates.Client, null, offline: true),
            () => [certificates.Root], new Names(first.Port, second.Port));
        await CallUntilAsync(channel, () => !first.Callers.IsEmpty && !second.Callers.IsEmpty);
        var (firstBefore, secondBefore) = (first.Callers.Count, second.Callers.Count);
        for (var call = 0; call < 20; call++) await CallAsync(channel);
        Assert.Equal((10, 10), (first.Callers.Count - firstBefore, second.Callers.Count - secondBefore));
    }

    // The lookup is the test's, so the address arrives when the test reports it; the first server's connection stays open throughout.
    [Fact]
    public async Task An_address_the_name_gains_receives_calls_while_the_first_connection_stays_open()
    {
        using var certificates = new TestCertificates(freshAuthority: true);
        await using var first = await Server.StartAsync(certificates.IssueWorkload("gateway"));
        await using var second = await Server.StartAsync(certificates.IssueWorkload("gateway"));
        var names = new Names(first.Port);
        using var channel = RemoteChannel.Create(new Uri("dns:///gateway.corfedo.test:8443"), SslStreamCertificateContext.Create(certificates.Client, null, offline: true),
            () => [certificates.Root], names);
        for (var call = 0; call < 10; call++) await CallAsync(channel);
        Assert.Equal((10, 0), (first.Callers.Count, second.Callers.Count));

        names.Report(first.Port, second.Port);
        await CallUntilAsync(channel, () => !second.Callers.IsEmpty);
        var (firstBefore, secondBefore) = (first.Callers.Count, second.Callers.Count);
        for (var call = 0; call < 20; call++) await CallAsync(channel);
        Assert.Equal((10, 10), (first.Callers.Count - firstBefore, second.Callers.Count - secondBefore));
        Assert.Equal(1, first.Connections);
    }

    private static async Task CallAsync(GrpcChannel channel) =>
        await channel.CreateCallInvoker().AsyncUnaryCall(Probe, null, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: Ct), []);

    // Calls until the condition holds; every call must succeed.
    private static async Task CallUntilAsync(GrpcChannel channel, Func<bool> reached)
    {
        var limit = DateTime.UtcNow.AddSeconds(15);
        while (!reached())
        {
            Assert.True(DateTime.UtcNow < limit, "The calls did not reach every address in time.");
            await CallAsync(channel);
        }
    }

    // A server certificate under the authority with exactly the subject alternative names the test adds.
    private static X509Certificate2 Issue(TestCertificates authority, Action<SubjectAlternativeNameBuilder> add)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=gateway", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(WorkloadCertificates.ServerAuthentication) }, true));
        var names = new SubjectAlternativeNameBuilder();
        add(names);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.Create(authority.Root, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }

    /// <summary>
    /// An HTTP/2 server on a loopback port with <c>certificate</c> that requires a client certificate and answers every gRPC call with an
    /// empty message. It records the client certificate of each call and counts its connections.
    /// </summary>
    private sealed class Server : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _connections;

        private Server(X509Certificate2 certificate)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listener =>
            {
                listener.Protocols = HttpProtocols.Http2;
                listener.Use(next => connection => { Interlocked.Increment(ref _connections); return next(connection); });
                listener.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = certificate, ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    ClientCertificateValidation = (_, _, _) => true
                });
            }));
            _app = builder.Build();
            _app.Run(async context =>
            {
                Callers.Enqueue(context.Connection.ClientCertificate?.Thumbprint);
                await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
                context.Response.ContentType = "application/grpc";
                await context.Response.Body.WriteAsync(new byte[5], context.RequestAborted);
                context.Response.AppendTrailer("grpc-status", "0");
            });
        }

        /// <summary>The thumbprint of the client certificate of each call received.</summary>
        public ConcurrentQueue<string?> Callers { get; } = new();
        public int Connections => Volatile.Read(ref _connections);
        public int Port { get; private set; }

        public static async Task<Server> StartAsync(X509Certificate2 certificate)
        {
            var server = new Server(certificate);
            await server._app.StartAsync(Ct);
            server.Port = server._app.ListenerAddress(Uri.UriSchemeHttps).Port;
            return server;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    /// <summary>The addresses of a name as the test reports them, in place of the DNS lookup: the loopback address on each reported port.</summary>
    private sealed class Names(params int[] ports) : ResolverFactory
    {
        private readonly Lock _gate = new();
        private Action<ResolverResult>? _listener;
        private int[] _ports = ports;

        public override string Name => "dns";
        public override Resolver Create(ResolverOptions options) => new Lookup(this);

        public void Report(params int[] ports)
        {
            lock (_gate) _ports = ports;
            Publish();
        }

        private void Publish()
        {
            int[] ports;
            lock (_gate) ports = _ports;
            _listener?.Invoke(ResolverResult.ForResult([.. ports.Select(port => new BalancerAddress(IPAddress.Loopback.ToString(), port))]));
        }

        private sealed class Lookup(Names names) : Resolver
        {
            public override void Start(Action<ResolverResult> listener) => names._listener = listener;
            public override void Refresh() => names.Publish();
        }
    }
}
