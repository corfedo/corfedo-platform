using System.Net;

namespace Corfedo.Testing.Transport;

/// <summary>
/// Sends requests for names under a test base domain to the loopback listener on the same port, with the original name as Host
/// (and therefore TLS SNI). Cookies are kept per original host, so host-only cookies stay separate per workspace host as in a
/// browser. The inner handler must not process cookies itself.
/// </summary>
public sealed class WorkspaceHostRouting(CookieContainer? cookies = null, string baseDomain = WorkspaceHostRouting.BaseDomain) : DelegatingHandler
{
    /// <summary>The base domain of test workspace hosts; the test server certificate covers its subdomains.</summary>
    public const string BaseDomain = "corfedo.test";
    public CookieContainer Cookies { get; } = cookies ?? new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var original = request.RequestUri!;
        if (original.Host.EndsWith("." + baseDomain, StringComparison.OrdinalIgnoreCase) || original.Host == baseDomain)
        {
            request.Headers.Host = original.IsDefaultPort ? original.Host : original.Authority;
            request.RequestUri = new UriBuilder(original) { Host = "localhost" }.Uri;
        }
        var header = Cookies.GetCookieHeader(original);
        if (header.Length > 0) request.Headers.Add("Cookie", header);
        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values) Cookies.SetCookies(original, value);
        request.RequestUri = original;
        return response;
    }
}
