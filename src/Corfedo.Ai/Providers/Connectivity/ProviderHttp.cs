using System.Net;
using System.Net.Sockets;

namespace Corfedo.Ai.Providers.Connectivity;

/// <summary>
/// The HTTP handler that provider calls share: the executor's SDK clients and the AI API's provider tests. Each caller gets its own
/// <see cref="HttpClient"/> over it, which authenticates every request with the connection's authenticator, so disposing an SDK client keeps
/// the pooled connections. Calls have no client timeout; callers end them
/// through their deadline and cancellation. The deployment's egress mode is checked when a connection is opened, on the addresses actually
/// connected to, so a host name that later resolves elsewhere cannot bypass it; connections therefore go to the provider directly, never
/// through a proxy. A blocked connection fails with <see cref="ProviderEndpointBlockedException"/> inside the HTTP exception. Redirects are not
/// followed, so a credential is only sent to the endpoint it was configured for.
/// </summary>
public sealed class ProviderHttp(HttpMessageHandler handler) : IDisposable
{
    public ProviderHttp(ProviderEgress egress) : this(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), UseProxy = false, AllowAutoRedirect = false, ConnectCallback = (context, cancellationToken) => ConnectAsync(egress, context, cancellationToken)
    }) { }

    public HttpClient Client(IProviderAuthenticator authenticator) =>
        new(new AuthenticatingHandler(handler, authenticator), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    public void Dispose() => handler.Dispose();

    internal static async ValueTask<Stream> ConnectAsync(ProviderEgress egress, SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        if (egress.Rejection(context.InitialRequestMessage.RequestUri!) is { } reason) throw new ProviderEndpointBlockedException(reason);
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0 || !addresses.All(egress.Allows))
            throw new ProviderEndpointBlockedException("The provider endpoint resolves to an address this deployment does not call.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

// Authenticates each request and sends it over the shared handler, which it does not dispose.
internal sealed class AuthenticatingHandler(HttpMessageHandler shared, IProviderAuthenticator authenticator) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _shared = new(shared, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await authenticator.AuthenticateAsync(request, cancellationToken);
        return await _shared.SendAsync(request, cancellationToken);
    }
}

/// <summary>A provider connection the deployment's egress mode does not allow; the message says why.</summary>
public sealed class ProviderEndpointBlockedException(string message) : Exception(message);
