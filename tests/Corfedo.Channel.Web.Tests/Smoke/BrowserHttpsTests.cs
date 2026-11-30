using System.Text.Json;
using System.Text.RegularExpressions;
using Corfedo.Testing.Hosting.EndToEnd;
using Corfedo.Testing.Processes;

namespace Corfedo.Channel.Web.Tests.Smoke;

[Trait("Category", "Smoke")]
public sealed class BrowserHttpsTests
{
    [Fact(Explicit = true)]
    public async Task Built_Web_HTTPS_is_ready_and_the_issuer_rejects_a_callback_without_authentication_state()
    {
        var connection = Guid.NewGuid();
        await using var web = await StartWebAsync(issuer: true);
        var args = new[] { "--silent", "--show-error", "--cacert", web.Platform.RootPath, "--connect-timeout", "3", "--max-time", "10" };
        var health = await TestProcess.RunAsync("curl", [.. args, "--fail", web.Origin + "/health/ready"], new Dictionary<string,string>(), "", TimeSpan.FromSeconds(15));
        Assert.Equal(0, health.ExitCode);
        using var ready = JsonDocument.Parse(health.StandardOutput); Assert.Equal("ready", ready.RootElement.GetProperty("status").GetString());
        // The issuer completes sign-ins on the workspace host and returns a failed callback to its sign-in page with the reason.
        var callback = await TestProcess.RunAsync("curl", [.. args, "--output", "/dev/null", "--write-out", "%{http_code} %{redirect_url}", $"{web.IssuerOrigin}/oauth/callback/{connection:N}?error=access_denied"], new Dictionary<string,string>(), "", TimeSpan.FromSeconds(15));
        Assert.Equal(0, callback.ExitCode);
        Assert.Equal($"303 {web.IssuerOrigin}/?signin=failed", callback.StandardOutput);
    }

    [Fact(Explicit = true)]
    public async Task Built_Web_serves_the_client_with_its_cache_and_security_headers()
    {
        await using var web = await StartWebAsync();
        var index = await GetAsync(web, "/");
        Assert.Equal(200, index.Status);
        var nonce = AssertDocument(index);
        var asset = Regex.Match(index.Body, "src=\"(/assets/[^\"]+\\.js)\"").Groups[1].Value;
        Assert.NotEmpty(asset);
        var script = await GetAsync(web, asset);
        Assert.Equal(200, script.Status);
        Assert.Equal("public,max-age=31536000,immutable", script.Headers["cache-control"]);
        Assert.Equal(Csp, script.Headers["content-security-policy"]);
        Assert.False(script.Headers.ContainsKey("content-encoding"));
        foreach (var encoding in new[] { "br", "gzip" })
        {
            var compressed = await GetAsync(web, asset, encoding);
            Assert.Equal(200, compressed.Status);
            Assert.Equal(encoding, compressed.Headers["content-encoding"]);
            Assert.Contains("Accept-Encoding", compressed.Headers["vary"]);
            Assert.Equal("public,max-age=31536000,immutable", compressed.Headers["cache-control"]);
            Assert.True(long.Parse(compressed.Headers["content-length"], System.Globalization.CultureInfo.InvariantCulture)
                < long.Parse(script.Headers["content-length"], System.Globalization.CultureInfo.InvariantCulture));
        }
        var icon = await GetAsync(web, "/branding/favicon.svg");
        Assert.Equal(200, icon.Status);
        Assert.Equal("public,max-age=3600", icon.Headers["cache-control"]);
        var route = await GetAsync(web, "/settings/members?tab=1");
        Assert.Equal(200, route.Status);
        var routeNonce = AssertDocument(route);
        Assert.NotEqual(nonce, routeNonce);
        Assert.Equal(index.Body.Replace(nonce, "", StringComparison.Ordinal), route.Body.Replace(routeNonce, "", StringComparison.Ordinal));
        // The stored document and its compressed variants are never served without a nonce.
        AssertDocument(await GetAsync(web, "/index.html"));
        AssertDocument(await GetAsync(web, "/index.html", "br"));
        // A client route is served whatever its last segment looks like.
        var package = await GetAsync(web, "/security/packages/npm.lodash.merge");
        Assert.Equal(200, package.Status);
        AssertDocument(package);
        // The Connect pages share the /connect prefix with the issuer's endpoints.
        var connect = await GetAsync(web, "/connect/sdk");
        Assert.Equal(200, connect.Status);
        AssertDocument(connect);
        foreach (var path in new[] { "/assets/missing.js", "/branding/missing.png", "/licenses/missing.txt", "/oauth/token", "/.well-known/oauth-authorization-server/mcp" })
            Assert.Equal(404, (await GetAsync(web, path)).Status);
        foreach (var path in new[] { "/assets/missing.js", "/web-api/unknown", "/api/unknown", "/mcp/unknown" })
            Assert.DoesNotContain("csp-nonce", (await GetAsync(web, path)).Body);
    }

    private sealed class Web(PlatformEnvironment platform, string origin, string? issuerOrigin) : IAsyncDisposable
    {
        public PlatformEnvironment Platform { get; } = platform;
        public string Origin { get; } = origin;
        public string? IssuerOrigin { get; } = issuerOrigin;
        public ValueTask DisposeAsync() => Platform.DisposeAsync();
    }

    /// <summary>
    /// One web replica and a gateway of a single-tenant installation whose setup has created its workspace, so the replica serves it, and
    /// with <paramref name="issuer"/> an issuer replica; no sign-in connection exists.
    /// </summary>
    private static async Task<Web> StartWebAsync(bool issuer = false)
    {
        var platform = await PlatformEnvironment.StartAsync();
        try
        {
            await platform.StartRoleAsync("gateway", 1);
            var replica = Assert.Single(await platform.StartRoleAsync("web", 1));
            var origin = new Uri($"https://localhost:{replica.GetMappedPublicPort(8081)}");
            using var setup = new InstallationSetup();
            await setup.StartAsync(origin, platform.SetupSecret);
            await setup.CreateWorkspaceAsync(origin, "Smoke", "smoke");
            await setup.WaitForWorkspaceAsync(origin);
            var issuerOrigin = issuer ? $"https://localhost:{Assert.Single(await platform.StartRoleAsync("issuer", 1)).GetMappedPublicPort(8081)}" : null;
            return new(platform, origin.GetLeftPart(UriPartial.Authority), issuerOrigin);
        }
        catch { await platform.DisposeAsync(); throw; }
    }

    private const string Csp = "default-src 'self'; script-src 'self'; style-src 'self'; style-src-elem 'self' 'unsafe-inline'; style-src-attr 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'; object-src 'none'";

    /// <summary>Asserts the document headers and returns the response's CSP nonce, which the document carries.</summary>
    private static string AssertDocument(Response response)
    {
        Assert.Equal(200, response.Status);
        Assert.Equal("no-store", response.Headers["cache-control"]);
        var policy = Regex.Match(response.Headers["content-security-policy"], "^(.*)style-src 'self' 'nonce-([A-Za-z0-9+/]{22}==)'(.*)$");
        Assert.True(policy.Success);
        var nonce = policy.Groups[2].Value;
        Assert.Equal(Csp, policy.Groups[1].Value + "style-src 'self'" + policy.Groups[3].Value);
        Assert.Contains($"<meta property=\"csp-nonce\" nonce=\"{nonce}\">", response.Body);
        Assert.DoesNotContain(WebAssets.NoncePlaceholder, response.Body);
        Assert.False(response.Headers.ContainsKey("content-encoding"));
        Assert.Equal("nosniff", response.Headers["x-content-type-options"]);
        Assert.Equal("no-referrer", response.Headers["referrer-policy"]);
        Assert.StartsWith("text/html", response.Headers["content-type"]);
        return nonce;
    }

    private sealed record Response(int Status, IReadOnlyDictionary<string, string> Headers, string Body);

    private static async Task<Response> GetAsync(Web web, string path, string? encoding = null)
    {
        var headers = Path.GetTempFileName();
        try
        {
            var result = await TestProcess.RunAsync("curl", ["--silent", "--show-error", "--cacert", web.Platform.RootPath, "--connect-timeout", "3",
                "--max-time", "10", "--dump-header", headers, .. encoding is null ? Array.Empty<string>() : ["--header", "Accept-Encoding: " + encoding],
                web.Origin + path], new Dictionary<string, string>(), "", TimeSpan.FromSeconds(15));
            Assert.Equal(0, result.ExitCode);
            var lines = await File.ReadAllLinesAsync(headers, TestContext.Current.CancellationToken);
            var status = int.Parse(lines[0].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
            var values = lines.Skip(1).Where(x => x.Contains(':')).ToDictionary(x => x[..x.IndexOf(':')].Trim().ToLowerInvariant(), x => x[(x.IndexOf(':') + 1)..].Trim());
            return new(status, values, result.StandardOutput);
        }
        finally { File.Delete(headers); }
    }
}
