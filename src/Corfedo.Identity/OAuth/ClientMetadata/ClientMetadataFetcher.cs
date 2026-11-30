using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Corfedo.Contracts.Identity;
using Corfedo.Runtime.Security;

namespace Corfedo.Identity.OAuth.ClientMetadata;

/// <summary>Why a document could not be used; a bounded set for metrics.</summary>
public enum FetchFailure { RateLimited, BlockedAddress, Network, Timeout, Status, ContentType, TooLarge, InvalidDocument, ClientIdMismatch }

/// <summary>
/// Fetches client metadata documents: HTTPS only, no redirects, no proxy, every resolved address public (unless development allows private
/// networks), connecting only to the checked addresses so a second resolution cannot substitute another one, with bounded time, size and
/// per-host rate. Failures are never cached.
/// </summary>
public sealed class ClientMetadataFetcher : IDisposable
{
    private readonly ClientMetadataOptions _options;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly SocketsHttpHandler _handler;
    private readonly PartitionedRateLimiter<string> _hosts;

    /// <param name="resolve">Resolves a host name to addresses; the system resolver when null.</param>
    public ClientMetadataFetcher(ClientMetadataOptions options, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        _options = options;
        _resolve = resolve ?? Dns.GetHostAddressesAsync;
        _handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.FetchTimeout, PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectCallback = ConnectAsync
        };
        if (options.TrustedRoots is { Count: > 0 } roots)
            _handler.SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, _, errors) => Trusted(roots, certificate, errors) };
        _hosts = PartitionedRateLimiter.Create<string, string>(host => RateLimitPartition.GetFixedWindowLimiter(host,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = options.FetchesPerHostPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    }

    /// <summary>A valid document with its clamped cache lifetime, or the failure kind and description.</summary>
    public sealed record Result
    {
        public ClientMetadataDocument? Document { get; init; }
        public TimeSpan CacheLifetime { get; init; }
        public FetchFailure? Kind { get; init; }
        public string? Failure { get; init; }
    }

    private static Result Failed(FetchFailure kind, string failure) => new() { Kind = kind, Failure = failure };

    public async Task<Result> FetchAsync(string clientId, CancellationToken cancellationToken)
    {
        if (!ClientIdentifiers.IsClientIdUrl(clientId)) return Failed(FetchFailure.InvalidDocument, "the client identifier is not a client metadata URL");
        var uri = new Uri(clientId);
        using var lease = _hosts.AttemptAcquire(uri.Host);
        if (!lease.IsAcquired) return Failed(FetchFailure.RateLimited, "fetch rate limit for the client host");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.FetchTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var client = new HttpClient(_handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK) return Failed(FetchFailure.Status, $"status {(int)response.StatusCode}");
            if (response.Content.Headers.ContentType?.MediaType is not { } media
                || media != "application/json" && !(media.StartsWith("application/", StringComparison.Ordinal) && media.EndsWith("+json", StringComparison.Ordinal)))
                return Failed(FetchFailure.ContentType, "content type is not JSON");
            if (response.Content.Headers.ContentLength > _options.MaximumBytes) return Failed(FetchFailure.TooLarge, "document too large");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[_options.MaximumBytes + 1];
            var read = 0;
            while (read < buffer.Length && await stream.ReadAsync(buffer.AsMemory(read), timeout.Token) is var count and > 0) read += count;
            if (read > _options.MaximumBytes) return Failed(FetchFailure.TooLarge, "document too large");
            var document = ClientMetadataDocument.Parse(buffer.AsSpan(0, read), clientId, out var reason);
            return document is null ? Failed(reason == ClientMetadataDocument.ClientIdMismatch ? FetchFailure.ClientIdMismatch : FetchFailure.InvalidDocument, reason!)
                : new() { Document = document, CacheLifetime = Lifetime(response.Headers.NonValidated.TryGetValues("Cache-Control", out var cache) ? cache : default) };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(FetchFailure.Timeout, "fetch timed out");
        }
        catch (HttpRequestException error)
        {
            return error.InnerException is BlockedAddressException blocked ? Failed(FetchFailure.BlockedAddress, blocked.Message) : Failed(FetchFailure.Network, "fetch failed");
        }
        // The connection failed while the body was read.
        catch (IOException)
        {
            return Failed(FetchFailure.Network, "fetch failed");
        }
    }

    /// <summary>
    /// The requested lifetime clamped to the configured bounds: the smallest <c>max-age</c> of all <c>Cache-Control</c> values, the minimum
    /// for <c>no-store</c>, <c>no-cache</c> or no <c>max-age</c>.
    /// </summary>
    private TimeSpan Lifetime(HeaderStringValues values)
    {
        TimeSpan? requested = null;
        foreach (var directive in values.SelectMany(x => x.Split(',')).Select(x => x.Trim()))
        {
            if (directive.StartsWith("no-store", StringComparison.OrdinalIgnoreCase) || directive.StartsWith("no-cache", StringComparison.OrdinalIgnoreCase))
                return _options.MinimumCacheLifetime;
            if (directive.StartsWith("max-age=", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(directive["max-age=".Length..].Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            {
                var age = TimeSpan.FromSeconds(Math.Min(seconds, (long)_options.MaximumCacheLifetime.TotalSeconds));
                if (requested is null || age < requested) requested = age;
            }
        }
        return requested is not { } value || value < _options.MinimumCacheLifetime ? _options.MinimumCacheLifetime
            : value > _options.MaximumCacheLifetime ? _options.MaximumCacheLifetime : value;
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        if (context.InitialRequestMessage.RequestUri?.Scheme != Uri.UriSchemeHttps) throw new BlockedAddressException("client metadata is fetched over HTTPS only");
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await _resolve(host, cancellationToken);
        if (addresses.Length == 0 || !_options.AllowPrivateNetwork && !addresses.All(PublicAddresses.IsPublic))
            throw new BlockedAddressException("the client host resolves to an address the issuer does not fetch from");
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

    // Additional roots extend the system trust; a name mismatch or any other error still fails.
    private static bool Trusted(X509Certificate2Collection roots, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors || certificate is not X509Certificate2 presented) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        return chain.Build(presented);
    }

    private sealed class BlockedAddressException(string message) : Exception(message);

    public void Dispose()
    {
        _handler.Dispose();
        _hosts.Dispose();
    }
}
