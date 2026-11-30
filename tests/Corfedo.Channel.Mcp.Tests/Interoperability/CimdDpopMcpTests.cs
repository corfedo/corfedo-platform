using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using static Corfedo.Channel.Mcp.Tests.Fixtures.McpText;

namespace Corfedo.Channel.Mcp.Tests.Interoperability;

[Trait("Category", "Integration")]
public sealed class CimdDpopMcpTests
{
    [Fact]
    public async Task A_dpop_bound_metadata_document_client_calls_tools_refreshes_and_every_invalid_proof_is_rejected()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await using var documents = await ClientMetadataDocumentServer.StartAsync();
        var clientId = documents.Url("cli");
        documents.Serve("cli", new Dictionary<string, object>
        {
            ["client_id"] = clientId, ["client_name"] = "DPoP CLI", ["redirect_uris"] = new[] { "http://localhost/callback" },
            ["grant_types"] = new[] { "authorization_code", "refresh_token" }, ["token_endpoint_auth_method"] = "none", ["dpop_bound_access_tokens"] = true
        });
        var issuer = await world.StartIssuerAsync(configuration: OAuthWorld.ClientMetadataDocuments,
            overrides: builder => OAuthWorld.TrustDocuments(builder, documents.Certificate), development: true);
        var server = await McpTestServer.StartAsync(world, f, remote: false);
        using var browser = issuer.Client();
        using var token = issuer.Client();
        await issuer.SignInAsync(browser);
        using var key = new DpopKey();

        var start = await OAuthClient.BeginAsync(browser, clientId: clientId, resource: OAuthWorld.McpUri.AbsoluteUri,
            scope: "corfedo:repositories:code:read offline_access");
        Assert.True(start.Page.StatusCode == HttpStatusCode.OK, start.Html);
        var code = OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start))!;
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.ExchangeAsync(token, code, start.Verifier, clientId: clientId)).Error);
        start = await OAuthClient.BeginAsync(browser, clientId: clientId, resource: OAuthWorld.McpUri.AbsoluteUri,
            scope: "corfedo:repositories:code:read offline_access");
        code = OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start))!;
        var tokens = await OAuthClient.ExchangeAsync(token, code, start.Verifier, clientId: clientId, proofKey: key);
        Assert.Equal("DPoP", tokens.TokenType);

        var proxy = new ProvingProxy(server.Address, key) { Token = tokens.AccessToken! };
        using var http = new HttpClient(proxy);
        var transportOptions = new HttpClientTransportOptions { Endpoint = OAuthWorld.McpUri, TransportMode = HttpTransportMode.StreamableHttp, EnableStandaloneGetStream = false };
        await using var transport = new HttpClientTransport(transportOptions, http);
        await using var client = await McpClient.CreateAsync(transport, new McpClientOptions { ClientInfo = new() { Name = "dpop-cli", Version = "1.0.0" } },
            cancellationToken: TestContext.Current.CancellationToken);
        var repositories = Names(Text(await client.CallToolAsync("list_repositories", cancellationToken: TestContext.Current.CancellationToken)));
        Assert.NotEmpty(repositories);
        async Task<Guid[]> ConnectionsAsync()
        {
            await using var db = world.Identity.SystemDb();
            return [.. (await db.ClientConnections.IgnoreQueryFilters().Where(x => x.ClientId == clientId).Select(x => x.ClientConnectionId)
                .ToListAsync(TestContext.Current.CancellationToken)).Order()];
        }
        var connections = await ConnectionsAsync();

        Assert.Equal("invalid_dpop_proof", (await OAuthClient.RefreshAsync(token, tokens.RefreshToken!, clientId: clientId)).Error);
        var refreshed = await OAuthClient.RefreshAsync(token, tokens.RefreshToken!, clientId: clientId, proofKey: key);
        Assert.Equal("DPoP", refreshed.TokenType);
        proxy.Token = refreshed.AccessToken!;
        Assert.Equal(repositories, Names(Text(await client.CallToolAsync("list_repositories", cancellationToken: TestContext.Current.CancellationToken))));
        // The refresh keeps the connection: the client holds the same connections as before.
        Assert.Equal(connections, await ConnectionsAsync());

        // Resource-side proof enforcement on the MCP endpoint.
        using var raw = server.Client();
        var access = refreshed.AccessToken!;
        var mcp = OAuthWorld.McpUri;
        using var otherKey = new DpopKey();
        // A DPoP failure keeps its own challenge, without the resource metadata or scope of the bearer challenge.
        var cases = new (string Why, string Scheme, string? Proof, string Error)[]
        {
            ("missing proof", "DPoP", null, "invalid_dpop_proof"),
            ("bearer scheme for a bound token", "Bearer", null, "invalid_token"),
            ("wrong ath", "DPoP", key.Proof("POST", mcp, tokens.AccessToken), "invalid_dpop_proof"),
            ("other key", "DPoP", otherKey.Proof("POST", mcp, access), "invalid_dpop_proof"),
            ("wrong method", "DPoP", key.Proof("GET", mcp, access), "invalid_dpop_proof"),
            ("wrong URL", "DPoP", key.Proof("POST", OAuthWorld.ApiUri, access), "invalid_dpop_proof")
        };
        foreach (var (why, scheme, proof, error) in cases)
        {
            using var response = await PostAsync(raw, scheme, access, proof);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, why + ": " + response.StatusCode);
            Assert.True($"DPoP algs=\"ES256\", error=\"{error}\"" == response.Headers.WwwAuthenticate.ToString(), why + ": " + response.Headers.WwwAuthenticate);
        }
        var once = key.Proof("POST", mcp, access);
        using (var accepted = await PostAsync(raw, "DPoP", access, once)) Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using (var replayed = await PostAsync(raw, "DPoP", access, once))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);
            Assert.Equal("DPoP algs=\"ES256\", error=\"invalid_dpop_proof\"", replayed.Headers.WwwAuthenticate.ToString());
        }
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string scheme, string token, string? proof)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"raw","version":"1.0.0"}}}""",
                Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new(scheme, token);
        if (proof is not null) request.Headers.Add("DPoP", proof);
        return client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static string Text(CallToolResult result)
    {
        Assert.True(result.IsError != true, JsonSerializer.Serialize(result));
        Assert.Null(result.StructuredContent);
        return Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
    }

    // Plays the client's DPoP layer and the TLS-terminating proxy: every request carries a fresh proof for its public URL and goes to the
    // loopback resource server.
    private sealed class ProvingProxy(Uri server, DpopKey key) : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        public string Token { get; set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            request.Headers.Authorization = new("DPoP", Token);
            request.Headers.Remove("DPoP");
            request.Headers.Add("DPoP", key.Proof(request.Method.Method, new Uri(uri.GetLeftPart(UriPartial.Path)), Token));
            request.Headers.Host = uri.Authority;
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.RequestUri = new Uri(server, uri.PathAndQuery);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
