using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Execution;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Balancer;
using Grpc.Net.Client.Configuration;

namespace Corfedo.Client.Transport;

/// <summary>
/// The HTTP/2 channel to a remote platform role. <c>https://host:port/</c> connects to one address over TLS; <c>dns:///host:port</c> resolves
/// every address of the name and balances calls across them round-robin over TLS; <c>http://host:port/</c> connects without TLS, for a hop
/// that a mesh or the network protects. Over TLS the channel presents the workload certificate with its intermediates, and accepts a server
/// certificate that matches the host name of the address, also when <c>dns:///</c> connects to the name's addresses, and chains, through the
/// intermediates the server sent, for server authentication to the CA bundle current at the handshake. A <c>dns:///</c> channel looks the name
/// up again every <see cref="ResolutionInterval"/> and when a connection breaks, so calls follow addresses added to and removed from the name
/// while its connections stay open. On the other addresses the bounded connection lifetime picks up DNS changes.
/// </summary>
public static class RemoteChannel
{
    public static readonly TimeSpan KeepAlivePingDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan KeepAlivePingTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ResolutionInterval = TimeSpan.FromSeconds(30);

    public static GrpcChannel Create(Uri address, SslStreamCertificateContext identity, Func<X509Certificate2Collection> authorities) =>
        Create(address, identity, authorities, new DnsResolverFactory(ResolutionInterval));

    /// <summary>The channel whose <c>dns:///</c> address <paramref name="resolver"/> resolves.</summary>
    public static GrpcChannel Create(Uri address, SslStreamCertificateContext identity, Func<X509Certificate2Collection> authorities, ResolverFactory resolver)
    {
        var balanced = address.Scheme == "dns";
        if (!balanced && address.Scheme is not ("https" or "http"))
            throw new ArgumentException("Remote roles require an https://, dns:/// or http:// address.", nameof(address));
        var handler = new SocketsHttpHandler
        {
            EnableMultipleHttp2Connections = true,
            KeepAlivePingDelay = KeepAlivePingDelay,
            KeepAlivePingTimeout = KeepAlivePingTimeout,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            PooledConnectionLifetime = ConnectionLifetime
        };
        handler.SslOptions.ClientCertificateContext = identity;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, remote, sent, errors) =>
        {
            if (remote is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
                return false;
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(authorities());
            // The intermediates the server sent; they are never trust anchors.
            if (sent is not null) chain.ChainPolicy.ExtraStore.AddRange(sent.ChainPolicy.ExtraStore);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
            using var remoteCertificate = X509CertificateLoader.LoadCertificate(remote.GetRawCertData());
            return chain.Build(remoteCertificate);
        };
        var options = new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
            MaxReceiveMessageSize = OperationMessages.MaximumBytes,
            MaxSendMessageSize = OperationMessages.MaximumBytes
        };
        if (balanced)
        {
            options.Credentials = ChannelCredentials.SecureSsl;
            options.ServiceConfig = new ServiceConfig { LoadBalancingConfigs = { new RoundRobinConfig() } };
            options.ServiceProvider = new Resolvers(resolver);
        }

        return GrpcChannel.ForAddress(address, options);
    }

    // The channel asks its service provider for resolver factories before its own, which looks a name up again only when a connection breaks.
    private sealed class Resolvers(ResolverFactory resolver) : IServiceProvider
    {
        private readonly ResolverFactory[] _factories = [resolver];

        public object? GetService(Type serviceType) => serviceType == typeof(IEnumerable<ResolverFactory>) ? _factories : null;
    }
}
