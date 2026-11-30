using System.Net;
using System.Net.Sockets;

namespace Corfedo.Testing.Hosting.EndToEnd;

/// <summary>
/// HTTP clients for the browser topology's workspace origins: every name resolves to loopback with the URL's port, as browsers resolve
/// names under <c>localhost</c>, and the front's certificate, issued by the environment's test root, is accepted.
/// </summary>
public static class LoopbackHttp
{
    public static SocketsHttpHandler Handler(CookieContainer? cookies = null) => new()
    {
        CookieContainer = cookies ?? new(), UseCookies = cookies is not null, AllowAutoRedirect = false,
        // The fixtures' certificates are issued by the environment's test root, which the test process does not trust.
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    };
}
