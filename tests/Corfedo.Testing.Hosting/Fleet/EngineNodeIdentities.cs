using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Testing.Transport;
using Grpc.Core;

namespace Corfedo.Testing.Hosting.Fleet;

/// <summary>
/// The engine nodes a test calls Control as. A call's <see cref="Headers"/> name the node; the handler sends the call over a mutual TLS connection
/// that presents that node's certificate, issued by the test CA (<see cref="TestCertificates.IssueEngine"/>) unless the test supplies one with
/// <see cref="Use"/>, and strips the header. A call without it presents no client certificate.
/// </summary>
public sealed class EngineNodeIdentities(X509Certificate2 root) : HttpMessageHandler
{
    private const string Header = "x-corfedo-test-engine-node";
    private readonly TestCertificates _certificates = new();
    private readonly ConcurrentDictionary<string, HttpMessageInvoker> _connections = new(StringComparer.Ordinal);
    private readonly Lazy<HttpMessageInvoker> _anonymous = new(() => Connection(root, null));

    /// <summary>The call headers that send a call as <paramref name="nodeId"/> with <paramref name="role"/>.</summary>
    public static Metadata Headers(string nodeId, NodeRole role) => new() { { Header, Key(nodeId, role) } };

    /// <summary>The engine role's segment of a SPIFFE ID.</summary>
    public static string Segment(NodeRole role) => role == NodeRole.Indexer ? "indexer" : "search";

    /// <summary>
    /// Sends later calls of <paramref name="nodeId"/> over a new connection that presents <paramref name="certificate"/> and sends
    /// <paramref name="intermediates"/> with it in the handshake.
    /// </summary>
    public void Use(string nodeId, NodeRole role, X509Certificate2 certificate, params X509Certificate2[] intermediates)
    {
        if (_connections.TryRemove(Key(nodeId, role), out var previous)) previous.Dispose();
        _connections[Key(nodeId, role)] = Connection(root, certificate, intermediates);
    }

    /// <summary>A certificate of the test CA for <paramref name="nodeId"/>, valid from <paramref name="notBefore"/>.</summary>
    public X509Certificate2 Issue(string nodeId, NodeRole role, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null) =>
        _certificates.IssueEngine(Segment(role), nodeId, notBefore: notBefore, notAfter: notAfter);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = request.Headers.TryGetValues(Header, out var values) ? values.Single() : null;
        request.Headers.Remove(Header);
        var connection = key is null ? _anonymous.Value : _connections.GetOrAdd(key, name =>
        {
            var (role, nodeId) = (name[..name.IndexOf('/')], name[(name.IndexOf('/') + 1)..]);
            return Connection(root, _certificates.IssueEngine(role, nodeId));
        });
        return connection.SendAsync(request, cancellationToken);
    }

    private static string Key(string nodeId, NodeRole role) => Segment(role) + "/" + nodeId;

    private static HttpMessageInvoker Connection(X509Certificate2 root, X509Certificate2? certificate, X509Certificate2[]? intermediates = null)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, server, _, errors) => TestCertificates.Trusts(root, server, errors);
        if (intermediates is { Length: > 0 })
            handler.SslOptions.ClientCertificateContext = System.Net.Security.SslStreamCertificateContext.Create(certificate!, [.. intermediates], offline: true);
        else if (certificate is not null) handler.SslOptions.ClientCertificates = [certificate];
        return new(handler);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var connection in _connections.Values) connection.Dispose();
            if (_anonymous.IsValueCreated) _anonymous.Value.Dispose();
            _certificates.Dispose();
        }
        base.Dispose(disposing);
    }
}
