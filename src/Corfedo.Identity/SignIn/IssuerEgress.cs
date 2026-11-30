using Corfedo.Contracts.Configuration;
using System.Net;
using System.Net.Sockets;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Security;

namespace Corfedo.Identity.SignIn;

/// <summary>Which OIDC issuers a deployment may call for discovery, keys and tokens.</summary>
public enum IssuerEgressMode
{
    /// <summary>HTTPS to host names whose every resolved address is public; the default.</summary>
    Strict,
    /// <summary>HTTPS to any address, including loopback and private networks.</summary>
    AllowPrivateNetwork
}

/// <summary>
/// The deployment's issuer egress setting (<c>Identity:IssuerEgress</c>), never a tenant setting. Workspace administrators name issuers,
/// so a strict deployment refuses issuers that resolve to internal addresses. Certificates are validated in every mode.
/// </summary>
public sealed class IssuerEgress : ISettings
{
    public static string Section => "Identity:IssuerEgress";

    public IssuerEgressMode Mode { get; set; } = IssuerEgressMode.Strict;

    public void Validate()
    {
        if (!Enum.IsDefined(Mode)) throw new InvalidOperationException("Identity:IssuerEgress:Mode is Strict or AllowPrivateNetwork.");
    }

    /// <summary>Rejects an issuer the mode does not allow when a connection is saved.</summary>
    public void RequireAllowed(Uri issuer)
    {
        if (Rejection(issuer) is { } reason) throw new OperationFailure(FailureCode.InvalidArgument, reason);
    }

    /// <summary>Why the mode does not allow calling this URL before its host is resolved, or null when it may be called.</summary>
    public string? Rejection(Uri endpoint) => Mode switch
    {
        _ when endpoint.Scheme != Uri.UriSchemeHttps => "This deployment calls issuers over HTTPS only.",
        IssuerEgressMode.Strict when endpoint.HostNameType is not UriHostNameType.Dns => "This deployment calls issuers by host name only.",
        _ => null
    };

    /// <summary>Whether the mode allows connecting to a resolved address.</summary>
    public bool Allows(IPAddress address) => Mode != IssuerEgressMode.Strict || PublicAddresses.IsPublic(address);
}

/// <summary>
/// The HTTP client for discovery, JWKS and token requests to configured issuers. The egress mode is checked when a connection is opened, on
/// the addresses actually connected to, so a host name that later resolves elsewhere cannot bypass it; connections therefore go to the
/// issuer directly, never through a proxy, and redirects are not followed.
/// </summary>
public sealed class IssuerHttp : IDisposable
{
    public IssuerHttp(IssuerEgress egress) : this(new SocketsHttpHandler(), egress) { }

    /// <summary>
    /// An issuer client over <paramref name="handler"/>, which keeps only its server certificate validation (<c>SslOptions</c>): the egress check,
    /// pooling, proxy and redirect settings are set here. Tests use it to trust the certificates of their providers.
    /// </summary>
    public IssuerHttp(SocketsHttpHandler handler, IssuerEgress egress)
    {
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);
        handler.UseProxy = false;
        handler.AllowAutoRedirect = false;
        handler.ConnectCallback = (context, cancellationToken) => ConnectAsync(egress, context, cancellationToken);
        Client = new(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public HttpClient Client { get; }

    public void Dispose() => Client.Dispose();

    private static async ValueTask<Stream> ConnectAsync(IssuerEgress egress, SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        if (egress.Rejection(context.InitialRequestMessage.RequestUri!) is { } reason) throw new HttpRequestException(reason);
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0 || !addresses.All(egress.Allows))
            throw new HttpRequestException("The issuer resolves to an address this deployment does not call.");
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
