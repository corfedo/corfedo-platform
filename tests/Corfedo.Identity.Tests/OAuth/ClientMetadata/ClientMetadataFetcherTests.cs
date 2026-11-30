using System.Net;
using System.Text;
using System.Text.Json;
using Corfedo.Identity.OAuth.ClientMetadata;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Identity.Tests.OAuth.ClientMetadata;

[Trait("Category", "Integration")]
public sealed class ClientMetadataFetcherTests : IAsyncLifetime
{
    private ClientMetadataDocumentServer _documents = null!;
    private readonly List<string> _resolved = [];

    public async ValueTask InitializeAsync() => _documents = await ClientMetadataDocumentServer.StartAsync();
    public async ValueTask DisposeAsync() => await _documents.DisposeAsync();

    private ClientMetadataFetcher Fetcher(bool allowPrivateNetwork = false, Action<ClientMetadataOptions>? configure = null, params string[] addresses)
    {
        var options = new ClientMetadataOptions { AllowPrivateNetwork = allowPrivateNetwork, TrustedRoots = [_documents.Certificate], FetchTimeout = TimeSpan.FromSeconds(1) };
        configure?.Invoke(options);
        return new(options, (host, _) =>
        {
            lock (_resolved) _resolved.Add(host);
            return Task.FromResult(host == ClientMetadataDocumentServer.ResolvedHost ? addresses.Select(IPAddress.Parse).ToArray() : []);
        });
    }

    private string Publish(string name, string host = ClientMetadataDocumentServer.ResolvedHost)
    {
        var clientId = _documents.Url(name, host);
        _documents.Serve(name, Document(clientId));
        return clientId;
    }

    private static Dictionary<string, object> Document(string clientId) => new()
    {
        ["client_id"] = clientId, ["client_name"] = "Example Agent", ["redirect_uris"] = new[] { "http://localhost/callback" },
        ["grant_types"] = new[] { "authorization_code", "refresh_token" }, ["token_endpoint_auth_method"] = "none"
    };

    [Fact]
    public async Task A_document_is_fetched_only_from_the_addresses_the_resolver_returned()
    {
        // The fake host exists only in the test resolver, so a fetch that resolved again on its own could not reach the server.
        using var fetcher = Fetcher(allowPrivateNetwork: true, addresses: "127.0.0.1");
        var clientId = Publish("agent");

        var result = await fetcher.FetchAsync(clientId, TestContext.Current.CancellationToken);

        Assert.Null(result.Failure);
        Assert.Equal(clientId, result.Document!.ClientId);
        Assert.True(result.Document.RefreshToken);
        Assert.False(result.Document.DpopBound);
        Assert.Equal(64, result.Document.Hash.Length);
        Assert.Equal([ClientMetadataDocumentServer.ResolvedHost], _resolved);
        Assert.Equal(1, _documents.Requests("agent"));
    }

    [Theory]
    [InlineData("127.0.0.1", "93.184.215.14")]
    [InlineData("93.184.215.14", "10.0.0.5")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("2001:4860:4860::8888", "fd00::1")]
    public async Task A_host_with_any_special_use_address_is_refused_without_connecting(params string[] addresses)
    {
        using var fetcher = Fetcher(addresses: addresses);
        var clientId = Publish("agent");

        var result = await fetcher.FetchAsync(clientId, TestContext.Current.CancellationToken);

        Assert.Null(result.Document);
        Assert.Equal("the client host resolves to an address the issuer does not fetch from", result.Failure);
        Assert.Equal(0, _documents.Requests("agent"));
    }

    [Fact]
    public async Task Literal_loopback_hosts_are_refused_unless_development_allows_private_networks()
    {
        var clientId = _documents.Url("agent", "127.0.0.1");
        _documents.Serve("agent", Document(clientId));
        using var strict = Fetcher();
        using var development = Fetcher(allowPrivateNetwork: true);

        Assert.Equal("the client host resolves to an address the issuer does not fetch from",
            (await strict.FetchAsync(clientId, TestContext.Current.CancellationToken)).Failure);
        Assert.Equal(0, _documents.Requests("agent"));
        Assert.NotNull((await development.FetchAsync(clientId, TestContext.Current.CancellationToken)).Document);
    }

    [Fact]
    public async Task Redirects_are_not_followed()
    {
        using var fetcher = Fetcher(allowPrivateNetwork: true, addresses: "127.0.0.1");
        var clientId = _documents.Url("moved", ClientMetadataDocumentServer.ResolvedHost);
        var target = Publish("agent");
        _documents.Serve("moved", context => { context.Response.Redirect(target); return Task.CompletedTask; });

        var result = await fetcher.FetchAsync(clientId, TestContext.Current.CancellationToken);

        Assert.Equal("status 302", result.Failure);
        Assert.Equal(0, _documents.Requests("agent"));
    }

    [Fact]
    public async Task Size_time_content_type_and_status_bounds_fail_the_fetch()
    {
        using var fetcher = Fetcher(allowPrivateNetwork: true, addresses: "127.0.0.1");
        string Serve(string name, Func<HttpContext, string, Task> respond)
        {
            var clientId = _documents.Url(name, ClientMetadataDocumentServer.ResolvedHost);
            _documents.Serve(name, context => respond(context, clientId));
            return clientId;
        }
        // A valid document padded past 5 KiB, with and without a declared length.
        static string Padded(string clientId) => JsonSerializer.Serialize(new Dictionary<string, object>(Document(clientId)) { ["padding"] = new string('x', 6000) });
        var cases = new (string ClientId, string Failure)[]
        {
            (Serve("declared", (context, id) =>
            {
                context.Response.ContentType = "application/json";
                var body = Encoding.UTF8.GetBytes(Padded(id));
                context.Response.ContentLength = body.Length;
                return context.Response.Body.WriteAsync(body).AsTask();
            }), "document too large"),
            (Serve("chunked", async (context, id) =>
            {
                context.Response.ContentType = "application/json";
                await context.Response.StartAsync();
                await context.Response.WriteAsync(Padded(id));
            }), "document too large"),
            (Serve("slow", async (context, id) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(3), context.RequestAborted);
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonSerializer.Serialize(Document(id)));
            }), "fetch timed out"),
            (Serve("truncated", async (context, id) =>
            {
                context.Response.ContentType = "application/json";
                context.Response.ContentLength = 1000;
                await context.Response.WriteAsync("{\"client_id\":");
                await context.Response.Body.FlushAsync();
                context.Abort();
            }), "fetch failed"),
            (Serve("html", (context, id) =>
            {
                context.Response.ContentType = "text/html";
                return context.Response.WriteAsync(JsonSerializer.Serialize(Document(id)));
            }), "content type is not JSON"),
            (_documents.Url("missing", ClientMetadataDocumentServer.ResolvedHost), "status 404")
        };
        foreach (var (clientId, failure) in cases)
        {
            var result = await fetcher.FetchAsync(clientId, TestContext.Current.CancellationToken);
            Assert.Null(result.Document);
            Assert.Equal(failure, result.Failure);
        }
    }

    [Theory]
    [InlineData(new[] { "public, max-age=300" }, 300)]
    [InlineData(new[] { "max-age=5" }, 60)]
    [InlineData(new[] { "max-age=999999999" }, 86_400)]
    [InlineData(new[] { "no-store" }, 60)]
    [InlineData(new[] { "max-age=600, no-cache" }, 60)]
    [InlineData(new[] { "public, max-age=3600", "max-age=900" }, 900)]
    [InlineData(new string[0], 60)]
    public async Task Cache_lifetimes_are_clamped_and_the_smallest_max_age_wins(string[] cacheControl, int seconds)
    {
        using var fetcher = Fetcher(allowPrivateNetwork: true, addresses: "127.0.0.1");
        var clientId = _documents.Url("agent", ClientMetadataDocumentServer.ResolvedHost);
        _documents.Serve("agent", context =>
        {
            context.Response.ContentType = "application/json";
            foreach (var value in cacheControl) context.Response.Headers.Append("Cache-Control", value);
            return context.Response.WriteAsync(JsonSerializer.Serialize(Document(clientId)));
        });

        var result = await fetcher.FetchAsync(clientId, TestContext.Current.CancellationToken);

        Assert.Null(result.Failure);
        Assert.Equal(TimeSpan.FromSeconds(seconds), result.CacheLifetime);
    }

    [Fact]
    public async Task The_per_host_fetch_limit_refuses_without_fetching()
    {
        using var fetcher = Fetcher(allowPrivateNetwork: true, options => options.FetchesPerHostPerMinute = 2, "127.0.0.1");
        var clientId = Publish("agent");

        Assert.NotNull((await fetcher.FetchAsync(clientId, TestContext.Current.CancellationToken)).Document);
        Assert.NotNull((await fetcher.FetchAsync(clientId, TestContext.Current.CancellationToken)).Document);
        Assert.Equal("fetch rate limit for the client host", (await fetcher.FetchAsync(clientId, TestContext.Current.CancellationToken)).Failure);
        Assert.Equal(2, _documents.Requests("agent"));
    }

    [Theory]
    [InlineData("http://client-metadata.test/clients/agent.json")]
    [InlineData("https://client-metadata.test/")]
    [InlineData("https://client-metadata.test/clients/agent.json?v=1")]
    [InlineData("https://client-metadata.test/clients/agent.json#fragment")]
    [InlineData("https://user@client-metadata.test/clients/agent.json")]
    [InlineData("https://client-metadata.test/clients/../agent.json")]
    public async Task Client_identifiers_that_are_not_metadata_urls_are_never_fetched(string clientId)
    {
        using var fetcher = Fetcher(allowPrivateNetwork: true, addresses: "127.0.0.1");

        Assert.Equal("the client identifier is not a client metadata URL", (await fetcher.FetchAsync(clientId, TestContext.Current.CancellationToken)).Failure);
        Assert.Empty(_resolved);
    }
}
