using System.Net;
using System.Net.Http.Json;
using Corfedo.Contracts.Hosting;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Corfedo.Identity.Tests.Hosting;

/// <summary>Two workspaces served by one issuer and one resource server, addressed only by their hosts.</summary>
[Trait("Category", "Integration")]
public sealed class WorkspaceHostTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly Uri Other = OAuthWorld.OtherIssuerUri;
    private OAuthWorld _world = null!;
    private IssuerServer _issuer = null!;
    private ApiServer _api = null!;

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        await _world.RegisterClientAsync();
        _issuer = await _world.StartIssuerAsync();
        _api = await _world.StartApiAsync();
    }

    public async ValueTask DisposeAsync() => await _world.DisposeAsync();

    private static Task<TokenResult> TokenAsync(HttpClient client, Uri origin, DpopKey proof, params (string Name, string? Value)[] fields) =>
        OAuthClient.TokenAsync(client, fields.Where(x => x.Value is not null).ToDictionary(x => x.Name, x => x.Value!), Ct,
            [proof.Proof(endpoint: new Uri(origin, "oauth/token"))]);

    private async Task<HttpStatusCode> ConnectionAsync(string token, Uri origin)
    {
        using var client = _api.Client(host: origin.Host);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        using var response = await client.GetAsync("/api/v1/connection", Ct);
        return response.StatusCode;
    }

    [Fact]
    public async Task Tokens_codes_refresh_tokens_and_assertions_of_one_workspace_are_rejected_by_the_other()
    {
        var a = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var b = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.OtherTenant);
        Assert.Equal(OAuthWorld.IssuerUri.AbsoluteUri, new JsonWebToken(a.AccessToken).Issuer);
        Assert.Equal(Other.AbsoluteUri, new JsonWebToken(b.AccessToken).Issuer);
        Assert.Equal(HttpStatusCode.OK, await ConnectionAsync(a.AccessToken, OAuthWorld.IssuerUri));
        Assert.Equal(HttpStatusCode.OK, await ConnectionAsync(b.AccessToken, Other));
        Assert.Equal(HttpStatusCode.Unauthorized, await ConnectionAsync(a.AccessToken, Other));
        Assert.Equal(HttpStatusCode.Unauthorized, await ConnectionAsync(b.AccessToken, OAuthWorld.IssuerUri));

        using var atOther = _issuer.Client(host: Other.Host);
        Assert.False((await OAuthClient.RefreshAsync(atOther, a.RefreshToken)).Succeeded);
        using var atFirst = _issuer.Client();
        Assert.True((await OAuthClient.RefreshAsync(atFirst, a.RefreshToken)).Succeeded);

        // A code issued on the first host cannot be redeemed on the other.
        using var browser = _issuer.Client();
        await _issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        var code = OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start))!;
        Assert.False((await OAuthClient.ExchangeAsync(atOther, code, start.Verifier)).Succeeded);

        // An API key of the first workspace cannot obtain tokens on the other host, whatever audience its assertion names.
        using var signing = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var key = await ApiKeyWorld.CreateAsync(_world, "Isolated", _world.Identity.Tenant, signing);
        foreach (var audience in new[] { OAuthWorld.IssuerUri, Other })
        {
            var refused = await TokenAsync(atOther, Other, proof, ("grant_type", "client_credentials"), ("client_id", key.ClientId),
                ("client_assertion_type", "urn:ietf:params:oauth:client-assertion-type:jwt-bearer"),
                ("client_assertion", signing.Assertion(key.ClientId, audience: audience.AbsoluteUri)));
            Assert.False(refused.Succeeded);
        }
        var issued = await OAuthClient.AssertionAsync(atFirst, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof);
        Assert.True(issued.Succeeded, issued.Error);
        Assert.Equal([OAuthWorld.ApiUri.AbsoluteUri], new JsonWebToken(issued.AccessToken).Audiences);
    }

    [Fact]
    public async Task After_a_slug_change_the_previous_host_keeps_credentials_working_and_redirects_pages()
    {
        var tenant = await Flows.NewTenantAsync(_world, "Renamed");
        var previous = await _world.OriginAsync(tenant);
        var issued = await Flows.AuthorizeAsync(_world, _issuer, tenant);
        using var signing = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var key = await ApiKeyWorld.CreateAsync(_world, "Renamed key", tenant, signing);
        Assert.Equal(previous, key.ApiBaseUri);

        var current = await Flows.RenameAsync(_world, tenant, "renamed-" + Guid.NewGuid().ToString("N")[..8]);
        await _issuer.WaitForHostAsync(current.Host);
        await _api.WaitForHostAsync(current.Host);

        // The access token issued under the previous host validates on both hosts of the workspace.
        Assert.Equal(HttpStatusCode.OK, await ConnectionAsync(issued.AccessToken, previous));
        Assert.Equal(HttpStatusCode.OK, await ConnectionAsync(issued.AccessToken, current));
        // Refresh is served on the alias, which keeps issuing for itself.
        using var alias = _issuer.Client(host: previous.Host);
        var refreshed = await OAuthClient.RefreshAsync(alias, issued.RefreshToken);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        Assert.Equal(previous.AbsoluteUri, new JsonWebToken(refreshed.AccessToken).Issuer);
        Assert.Equal([WorkspaceResources.Api(previous).AbsoluteUri], new JsonWebToken(refreshed.AccessToken).Audiences);

        // An API key configured with the previous host obtains a token from the canonical issuer its discovery names and calls the alias.
        using var canonical = _issuer.Client(host: current.Host);
        var keyToken = await TokenAsync(canonical, current, proof, ("grant_type", "client_credentials"), ("client_id", key.ClientId),
            ("client_assertion_type", "urn:ietf:params:oauth:client-assertion-type:jwt-bearer"),
            ("client_assertion", signing.Assertion(key.ClientId, audience: current.AbsoluteUri)));
        Assert.True(keyToken.Succeeded, keyToken.Error);
        using var reader = proof.Client(_api, keyToken.AccessToken!, WorkspaceResources.Api(previous));
        Assert.True((await reader.GetAsync("/api/v1/connection", Ct)).IsSuccessStatusCode);

        // New issuance is refused on the alias.
        var aliasKey = await TokenAsync(alias, previous, proof, ("grant_type", "client_credentials"), ("client_id", key.ClientId),
            ("client_assertion_type", "urn:ietf:params:oauth:client-assertion-type:jwt-bearer"),
            ("client_assertion", signing.Assertion(key.ClientId, audience: previous.AbsoluteUri)));
        Assert.False(aliasKey.Succeeded);
        // The test cookie container is not host-scoped, so a session signed in on the canonical host reaches the alias.
        var cookies = new CookieContainer();
        using var signedIn = _issuer.Client(cookies: cookies, host: current.Host);
        await _issuer.SignInAsync(signedIn);
        using var aliasBrowser = _issuer.Client(cookies: cookies, host: previous.Host);
        // Authorization on the alias shows the new MCP address in the browser instead of an interaction or a client redirect.
        var start = await OAuthClient.BeginAsync(aliasBrowser, resource: WorkspaceResources.Mcp(previous).AbsoluteUri);
        Assert.Equal(HttpStatusCode.BadRequest, start.Page.StatusCode);
        Assert.Null(start.Page.Headers.Location);
        Assert.DoesNotContain("name=\"Interaction\"", start.Html);
        Assert.Contains("This workspace has moved", start.Html);
        Assert.Contains(WorkspaceResources.Mcp(current).AbsoluteUri, start.Html);

        // Pages on the alias redirect permanently to the same path on the canonical host.
        using var page = await alias.GetAsync("/repos?tab=1", Ct);
        Assert.Equal(HttpStatusCode.PermanentRedirect, page.StatusCode);
        Assert.Equal(new Uri(current, "repos?tab=1"), page.Headers.Location);
    }

    [Fact]
    public async Task Unknown_hosts_and_workspace_paths_on_the_finder_are_not_found()
    {
        foreach (var (host, path) in new[]
        {
            ("attacker.test", "/.well-known/openid-configuration"), ("unknown." + OAuthWorld.BaseDomain, "/api/v1/authentication"),
            ("a.b." + OAuthWorld.BaseDomain, "/oauth/token"), (OAuthWorld.BaseDomain, "/"), (OAuthWorld.Hosting.FinderOrigin!.Host, "/api/v1/authentication"),
            (OAuthWorld.Hosting.FinderOrigin!.Host, "/.well-known/openid-configuration")
        })
        {
            // The browser listener's certificate covers only the workspace hosts; the proxy in front of the issuer receives the others.
            using var client = _issuer.Client(host: host, proxied: true);
            using var response = await client.GetAsync(path, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{host}{path}: {response.StatusCode}");
        }
        using var upper = _issuer.Client(host: OAuthWorld.IssuerUri.Host.ToUpperInvariant());
        Assert.Equal(HttpStatusCode.OK, (await upper.GetAsync("/.well-known/openid-configuration", Ct)).StatusCode);
    }

    [Fact]
    public async Task Forwarded_hosts_are_never_read_and_only_trusted_proxies_assert_the_scheme()
    {
        // A trusted network asserts the scheme, but never the host: the Host header alone selects the workspace.
        var trusted = await _world.StartApiAsync(configuration: new Dictionary<string, string?>
            { ["Hosting:TrustedProxies:0"] = "127.0.0.0/8", ["Hosting:TrustedProxies:1"] = "::1", ["Hosting:ProxyHops"] = "2" },
            map: app => app.MapGet("/probe", (HttpContext http) =>
                Results.Json(new { origin = http.Features.Get<RequestHost>()!.Origin.AbsoluteUri, scheme = http.Request.Scheme })));
        using var proxied = trusted.Client(https: false, host: Other.Host);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/probe");
        request.Headers.Add("X-Forwarded-Host", OAuthWorld.IssuerUri.Host);
        request.Headers.Add("X-Forwarded-Proto", "https");
        var asserted = await (await proxied.SendAsync(request, Ct)).Content.ReadFromJsonAsync<Probe>(Ct);
        Assert.Equal(Other.AbsoluteUri, asserted!.Origin);
        Assert.Equal("https", asserted.Scheme);

        var server = await _world.StartApiAsync(configuration: new Dictionary<string, string?> { ["Hosting:TrustedProxies:0"] = "192.0.2.1" }, map: app => app.MapGet("/probe", (HttpContext http) =>
            Results.Json(new { origin = http.Features.Get<RequestHost>()!.Origin.AbsoluteUri, scheme = http.Request.Scheme })));
        using var client = server.Client(https: false, host: Other.Host);
        using var forwarded = new HttpRequestMessage(HttpMethod.Get, "/probe");
        forwarded.Headers.Add("X-Forwarded-Host", OAuthWorld.IssuerUri.Host);
        forwarded.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await client.SendAsync(forwarded, Ct);
        var probe = await response.Content.ReadFromJsonAsync<Probe>(Ct);
        Assert.Equal(Other.AbsoluteUri, probe!.Origin);
        Assert.Equal("http", probe.Scheme);
        using var unknown = server.Client(https: false, host: "attacker.test");
        using var spoofed = new HttpRequestMessage(HttpMethod.Get, "/probe");
        spoofed.Headers.Add("X-Forwarded-Host", OAuthWorld.IssuerUri.Host);
        Assert.Equal(HttpStatusCode.NotFound, (await unknown.SendAsync(spoofed, Ct)).StatusCode);
    }

    [Fact]
    public async Task Reserved_names_and_a_mismatched_mode_fail_startup()
    {
        await WorkspaceHosts.AssertConsistentAsync(new(_world.Database.ConnectionString), OAuthWorld.Hosting, Ct);
        var reserved = new HostingOptions
        {
            Mode = HostingMode.MultiTenant, BaseDomain = OAuthWorld.BaseDomain, FinderOrigin = OAuthWorld.Hosting.FinderOrigin, ReservedSlugs = ["tenant-b"]
        };
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => WorkspaceHosts.AssertConsistentAsync(new(_world.Database.ConnectionString), reserved, Ct));
        Assert.Contains("tenant-b", failure.Message);
        // A built-in reserved name stored before it was reserved, as an alias.
        await using (var db = _world.Identity.SystemDb())
        {
            db.TenantSlugs.Add(new() { Slug = "billing", TenantId = _world.Identity.OtherTenant, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        failure = await Assert.ThrowsAsync<InvalidOperationException>(() => WorkspaceHosts.AssertConsistentAsync(new(_world.Database.ConnectionString), OAuthWorld.Hosting, Ct));
        Assert.Contains("billing", failure.Message);
        var single = new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.com/") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => WorkspaceHosts.AssertConsistentAsync(new(_world.Database.ConnectionString), single, Ct));
    }

    [Theory]
    [InlineData("finder-unreserved")]
    [InlineData("finder-nested")]
    [InlineData("single-label-domain")]
    [InlineData("uppercase-domain")]
    [InlineData("single-with-base-domain")]
    [InlineData("multi-with-public-origin")]
    [InlineData("http-origin")]
    [InlineData("origin-with-path")]
    [InlineData("reserved-malformed")]
    [InlineData("proxy-network-prefix")]
    [InlineData("proxy-hops")]
    public void Invalid_hosting_configuration_fails_validation(string defect)
    {
        var options = defect switch
        {
            "finder-unreserved" => Multi(finder: "https://find." + OAuthWorld.BaseDomain + "/"),
            "finder-nested" => Multi(finder: "https://a.app." + OAuthWorld.BaseDomain + "/"),
            "single-label-domain" => Multi(baseDomain: "localhost"),
            "uppercase-domain" => Multi(baseDomain: "Corfedo.Test"),
            "single-with-base-domain" => new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.com/"), BaseDomain = "example.com" },
            "multi-with-public-origin" => new HostingOptions
            {
                Mode = HostingMode.MultiTenant, BaseDomain = OAuthWorld.BaseDomain, FinderOrigin = OAuthWorld.Hosting.FinderOrigin, PublicOrigin = new("https://code.example.com/")
            },
            "http-origin" => new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("http://code.example.com/") },
            "origin-with-path" => new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.com/corfedo/") },
            "proxy-network-prefix" => new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.com/"), TrustedProxies = ["10.0.0.0/33"] },
            "proxy-hops" => new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.com/"), TrustedProxies = ["10.0.0.0/16"], ProxyHops = 0 },
            _ => new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.com/"), ReservedSlugs = ["Not--valid"] }
        };
        Assert.Throws<InvalidOperationException>(options.Validate);
        Multi().Validate();
        Multi(finder: "https://" + OAuthWorld.BaseDomain + "/").Validate();
        new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.com/"), TrustedProxies = ["10.0.0.0/16", "192.0.2.1", "2001:db8::/32"], ProxyHops = 2 }.Validate();
        new HostingOptions { Mode = HostingMode.MultiTenant, BaseDomain = OAuthWorld.BaseDomain, FinderOrigin = new("https://find." + OAuthWorld.BaseDomain + "/"), ReservedSlugs = ["find"] }.Validate();
    }

    private static HostingOptions Multi(string? finder = null, string? baseDomain = null) => new()
    {
        Mode = HostingMode.MultiTenant, BaseDomain = baseDomain ?? OAuthWorld.BaseDomain, FinderOrigin = new(finder ?? OAuthWorld.Hosting.FinderOrigin!.AbsoluteUri)
    };

    private sealed record Probe(string Origin, string Scheme);
}
