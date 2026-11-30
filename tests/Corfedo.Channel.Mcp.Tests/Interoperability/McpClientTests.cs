using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Corfedo.Channel.Mcp.Tests.Fixtures.McpText;

namespace Corfedo.Channel.Mcp.Tests.Interoperability;

[Trait("Category", "Integration")]
public sealed class McpClientTests
{
    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task Framework_client_discovers_authorizes_calls_refreshes_and_reconnects(string protocol)
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(EngineReadResponses.Found(request));
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync("mcp-sdk");
        var issuer = await world.StartIssuerAsync();
        var server = await McpTestServer.StartAsync(world, f, true);
        using var browser = issuer.Client();
        await issuer.SignInAsync(browser);
        var proxy = new LoopbackProxy(issuer.Address, server.Address);
        using var http = new HttpClient(proxy);
        var cache = new MemoryTokens();
        var authorizations = 0;
        var oauth = new ClientOAuthOptions
        {
            ClientId = OAuthWorld.ClientId("mcp-sdk"), RedirectUri = new(OAuthClient.Redirect), TokenCache = cache,
            AuthorizationCallbackHandler = async (context, cancellationToken) =>
            {
                authorizations++;
                Assert.Equal(OAuthWorld.IssuerUri.Authority, context.AuthorizationUri.Authority);
                var (url, page) = await OAuthClient.RequestAsync(browser, context.AuthorizationUri.PathAndQuery);
                using var _ = page;
                var html = await page.Content.ReadAsStringAsync(cancellationToken);
                Assert.True(page.StatusCode == HttpStatusCode.OK, string.Join("; ", proxy.Outcomes));
                using var response = await OAuthClient.SubmitAsync(browser, new("", "", url, page, html));
                Assert.NotNull(OAuthClient.Code(response));
                return new AuthorizationResult { Code = OAuthClient.Code(response), State = OAuthClient.Parameter(response, "state"), Iss = OAuthClient.Parameter(response, "iss") };
            }
        };
        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = OAuthWorld.McpUri, TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false, OAuth = oauth
        };
        var clientOptions = new McpClientOptions { ProtocolVersion = protocol, ClientInfo = new() { Name = "integration-client", Version = "2.2.0" } };
        await using var transport = new HttpClientTransport(transportOptions, http);
        await using var client = await McpClient.CreateAsync(transport, clientOptions, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, authorizations);
        if (protocol == "2025-11-25")
        {
            // Clients show the server's title, description and icon; the icon travels inline, so they need no request to the deployment.
            Assert.Equal("Corfedo", client.ServerInfo!.Title);
            Assert.False(string.IsNullOrEmpty(client.ServerInfo.Description));
            var icon = Assert.Single(client.ServerInfo.Icons!);
            Assert.StartsWith("data:image/svg+xml;base64,", icon.Source);
            Assert.Equal("image/svg+xml", icon.MimeType);
        }
        // The client requested the challenge's scopes, security read among them, so the security tools are offered too.
        Assert.Equal(11, (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Count);
        var repositories = Names(Text(await client.CallToolAsync("list_repositories", cancellationToken: TestContext.Current.CancellationToken)));
        Assert.NotEmpty(repositories);
        var query = new Dictionary<string, object?> { ["query"] = "\"needle\"", ["limit"] = 1 };
        var page = Text(await client.CallToolAsync("search_code", query, cancellationToken: TestContext.Current.CancellationToken));
        var fileArgs = new Dictionary<string, object?> { ["repository"] = Headers(page)[0].Repository, ["path"] = Paths(page)[0] };
        Assert.Equal("0123456789ab\n", Source(Text(await client.CallToolAsync("read_file", fileArgs, cancellationToken: TestContext.Current.CancellationToken))));
        var parallel = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.CallToolAsync("list_repositories").AsTask()));
        Assert.All(parallel, result => Assert.Equal(repositories, Names(Text(result))));
        await using (var db = world.Identity.SystemDb())
            await db.AuthenticationSessions.Where(x => x.ActorId == world.Identity.Actor).ExecuteUpdateAsync(update => update.SetProperty(x => x.RevokedAt, DateTimeOffset.UtcNow), cancellationToken: TestContext.Current.CancellationToken);
        var previous = cache.Value!;
        Assert.NotNull(previous.RefreshToken);
        cache.Expire();
        Assert.Equal(repositories, Names(Text(await client.CallToolAsync("list_repositories", cancellationToken: TestContext.Current.CancellationToken))));
        Assert.Equal(1, authorizations);
        Assert.NotEqual(previous.AccessToken, cache.Value!.AccessToken);
        Assert.NotEqual(previous.RefreshToken, cache.Value.RefreshToken);
        await using var reconnectTransport = new HttpClientTransport(transportOptions, http);
        await using var reconnect = await McpClient.CreateAsync(reconnectTransport, clientOptions, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(repositories, Names(Text(await reconnect.CallToolAsync("list_repositories", cancellationToken: TestContext.Current.CancellationToken))));
        Assert.Equal(1, authorizations);
        // A refresh and a reconnect keep the one connection the authorization created.
        await using (var db = world.Identity.SystemDb())
            Assert.Single(await db.ClientConnections.IgnoreQueryFilters().Where(x => x.ClientId == OAuthWorld.ClientId("mcp-sdk")).ToListAsync(TestContext.Current.CancellationToken));
        var normal = f.First.OnCall!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnCall = f.Second.OnCall = async (_, context) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken); }
            finally { observed.TrySetResult(); }
            throw new InvalidOperationException("The engine request must be cancelled.");
        };
        using var cancelled = new CancellationTokenSource();
        var pending = client.CallToolAsync("search_code", query, cancellationToken: cancelled.Token).AsTask();
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken); }
        finally { cancelled.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        f.First.OnCall = f.Second.OnCall = normal;
        Assert.Single(Paths(Text(await client.CallToolAsync("search_code", query, cancellationToken: TestContext.Current.CancellationToken))));
    }

    private static string Text(CallToolResult result)
    {
        Assert.True(result.IsError != true, JsonSerializer.Serialize(result));
        Assert.Null(result.StructuredContent);
        return Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
    }

    // Test-only TLS termination routes configured public identities to real loopback HTTP servers.
    // The workspace host's MCP routes go to the resource server; its OAuth routes go to the issuer.
    private sealed class LoopbackProxy(Uri issuer, Uri mcp) : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Outcomes { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host != OAuthWorld.IssuerUri.Host) throw new InvalidOperationException("Unexpected OAuth destination.");
            var address = uri.AbsolutePath.StartsWith("/mcp", StringComparison.Ordinal) || uri.AbsolutePath.StartsWith(Corfedo.Channel.Mcp.McpEndpoints.MetadataPrefix, StringComparison.Ordinal)
                ? mcp : issuer;
            request.Headers.Host = uri.Authority;
            request.Headers.Remove("X-Forwarded-Proto");
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.RequestUri = new Uri(address, uri.PathAndQuery);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (uri.AbsolutePath == "/oauth/token")
                {
                    var fields = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                    using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    var error = result.RootElement.TryGetProperty("error", out var value) ? value.GetString() : "success";
                    Outcomes.Add($"{fields.GetValueOrDefault("grant_type")} resource={fields.GetValueOrDefault("resource")} client={fields.GetValueOrDefault("client_id")} => {error}");
                }
                return response;
            }
            finally { request.RequestUri = uri; }
        }
    }

    private sealed class MemoryTokens : ITokenCache
    {
        private TokenContainer? _value;
        public TokenContainer? Value => Volatile.Read(ref _value);
        public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken) { Volatile.Write(ref _value, tokens); return ValueTask.CompletedTask; }
        public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Value);
        public void Expire()
        {
            var current = Value!;
            Volatile.Write(ref _value, new() { AccessToken = current.AccessToken, RefreshToken = current.RefreshToken, TokenType = current.TokenType,
                ClientId = current.ClientId, ClientSecret = current.ClientSecret, TokenEndpointAuthMethod = current.TokenEndpointAuthMethod,
                AuthorizationServer = current.AuthorizationServer, Scope = current.Scope, ExpiresIn = 0, ObtainedAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        }
    }
}
