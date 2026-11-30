using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Runtime.Security;
using Grpc.Health.V1;
using Grpc.Net.Client;

namespace Corfedo.Features.Search.Engine;

/// <summary>
/// The Gateway's channel to one search node incarnation over mutual TLS. The Gateway presents its workload identity and accepts the server only
/// when its certificate chains to the CA bundle, names the node's engine identity <c>/engine/search/&lt;node ID&gt;</c> and is not issued before
/// the node's revocation watermark; host names are not checked. Gateway leases and admission own its use.
/// </summary>
public sealed class EngineReadChannel : IDisposable
{
    private readonly GrpcChannel _channel;
    private long _serverNotAfter = DateTimeOffset.MaxValue.UtcTicks;
    public EngineQuery.EngineQueryClient Query { get; }
    public EngineContent.EngineContentClient Content { get; }
    public Health.HealthClient Health { get; }

    /// <summary>The earliest expiry of the server certificates this channel's connections accepted; the maximum before the first handshake.</summary>
    public DateTimeOffset ServerNotAfter => new(Interlocked.Read(ref _serverNotAfter), TimeSpan.Zero);

    public EngineReadChannel(EngineReadNode node, WorkloadCredentials credentials, TimeProvider time, TimeSpan connectTimeout)
    {
        if (!Uri.TryCreate(node.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "https"
            || endpoint.UserInfo.Length != 0 || endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new InvalidOperationException("Engine reads require the node's HTTPS root.");
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, EnableMultipleHttp2Connections = true,
            ConnectTimeout = connectTimeout,
            // The gateway keeps one warm connection per node incarnation, so searches skip TCP, TLS and HTTP/2 setup. Pings on idle connections
            // detect a node or network path that disappeared without closing it.
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always
        };
        handler.SslOptions.ClientCertificateContext = credentials.Identity.TlsContext;
        // The certificate is checked here against the CA bundle and the node's engine identity, so the platform's chain and name errors do not
        // decide.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
        {
            if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return false;
            using var server = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            var identity = EngineIdentity.Verify(credentials, server, chain?.ChainPolicy.ExtraStore ?? [], WorkloadCertificates.ServerAuthentication,
                time.GetUtcNow(), out string? _);
            if (identity is null || identity.Role != EngineNodeRole.Search || identity.NodeId != node.NodeId
                || node.RevokedBefore is { } revoked && identity.NotBefore < revoked) return false;
            long current;
            do current = Interlocked.Read(ref _serverNotAfter);
            while (identity.NotAfter.UtcTicks < current && Interlocked.CompareExchange(ref _serverNotAfter, identity.NotAfter.UtcTicks, current) != current);
            return true;
        };
        _channel = GrpcChannel.ForAddress(endpoint, new()
        {
            HttpHandler = handler, DisposeHttpClient = true, MaxReceiveMessageSize = EngineLimits.MaxMessageBytes,
            MaxSendMessageSize = EngineLimits.MaxMessageBytes, MaxRetryAttempts = 1
        });
        Query = new(_channel);
        Content = new(_channel);
        Health = new(_channel);
    }

    public void Dispose() => _channel.Dispose();
}
