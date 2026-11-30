using System.Net;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Channel.Mcp.Composition;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Identity.Composition;
using Corfedo.Runtime.Hosting;
using Corfedo.Testing.Changes;
using Corfedo.Testing.Hosting.Composition;
using Corfedo.Testing.Postgres;
using Corfedo.Troupe.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Channel.Mcp.Tests.Transport;

[Trait("Category", "Integration")]
public sealed class McpTransportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Slug = "acme";

    private static readonly HostingOptions Hosting = new()
    {
        Mode = HostingMode.MultiTenant, BaseDomain = "corfedo.test", FinderOrigin = new("https://app.corfedo.test/"),
        TrustedProxies = [IPAddress.Loopback.ToString(), IPAddress.IPv6Loopback.ToString()]
    };

    // The MCP channel with its token validation, a slice within the mcp profile behind the loopback proxy, over a workspace of its own. The probe
    // endpoint is labelled for the Mcp channel beside the MCP server's own endpoint and admits requests without a token; it ends as the
    // X-Test-Outcome header says: a bare 403 or 503 status, or a transient database failure.
    private sealed class Server : IAsyncDisposable
    {
        private readonly PostgresDatabase _database;
        private readonly ProfileFiles _files;
        private readonly WebApplication _app;

        private Server(PostgresDatabase database, ProfileFiles files, WebApplication app, HttpClient client) =>
            (_database, _files, _app, Client) = (database, files, app, client);

        public HttpClient Client { get; }

        public static async Task<Server> StartAsync()
        {
            var database = await PostgresDatabase.CreateAsync();
            var files = new ProfileFiles();
            WebApplication? app = null;
            try
            {
                await using (var db = new CorfedoDbContext(ProductDatabaseOptions.Create(database.ConnectionString), new() { Kind = DatabaseAccessKind.System }))
                {
                    var tenant = Guid.NewGuid();
                    db.Tenants.Add(new() { TenantId = tenant, Name = "Acme", Slug = Slug });
                    db.TenantSlugs.Add(new() { Slug = Slug, TenantId = tenant, CreatedAt = DateTimeOffset.UtcNow });
                    db.TenantAccessStates.Add(new() { TenantId = tenant });
                    await db.SaveChangesAsync(Ct);
                }
                app = ProfileHost.BuildWebSlice("mcp", root =>
                {
                    root.Requires<McpChannel>().Requires<McpTokenValidation>().Requires<PublicListener>().Requires<OperationCatalogueComponent>();
                    root.Endpoints(endpoints => endpoints.MapPost(Probe, (HttpContext http) => http.Request.Headers["X-Test-Outcome"].ToString() switch
                    {
                        "denied" => Results.StatusCode(StatusCodes.Status403Forbidden),
                        "transient" => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
                        "unavailable" => throw new Npgsql.NpgsqlException("The database connection broke.", new System.Net.Sockets.SocketException()),
                        _ => Results.Empty
                    }).WithMetadata(new ChannelAdmission { Channel = InvocationChannel.Mcp, Optional = true }));
                }, ProfileHost.Configuration(files, Hosting, await database.CreateRuntimeConnectionAsync(), null));
                await app.StartAsync(Ct);
                await FeedClocks.ReadyAsync(app.Services);
                var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = app.ListenerAddress(Uri.UriSchemeHttp, "127.0.0.1") };
                client.DefaultRequestHeaders.Host = $"{Slug}.{Hosting.BaseDomain}";
                client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
                return new Server(database, files, app, client);
            }
            catch
            {
                if (app is not null) await app.DisposeAsync();
                files.Dispose();
                await database.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync(Ct);
            await _app.DisposeAsync();
            _files.Dispose();
            await _database.DisposeAsync();
        }
    }

    private const string Probe = "/mcp/probe";

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string? outcome = null, string? origin = null, int bytes = 2,
        string path = Probe)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(new string(' ', bytes), Encoding.UTF8, "application/json") };
        if (outcome is not null) request.Headers.Add("X-Test-Outcome", outcome);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await client.SendAsync(request, Ct);
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(2, body.RootElement.EnumerateObject().Count());
        Assert.False(string.IsNullOrEmpty(body.RootElement.GetProperty("correlationId").GetString()));
        return body.RootElement.GetProperty("error").GetString();
    }

    // A request without a token is refused by admission at the MCP server's endpoint; the probe's outcomes end after admission.
    [Theory]
    [InlineData("unauthenticated", HttpStatusCode.Unauthorized, "unauthenticated")]
    [InlineData("denied", HttpStatusCode.Forbidden, "permission_denied")]
    [InlineData("unavailable", HttpStatusCode.ServiceUnavailable, "unavailable")]
    [InlineData("transient", HttpStatusCode.ServiceUnavailable, "unavailable")]
    public async Task Admission_failures_get_the_mcp_error_body(string outcome, HttpStatusCode status, string code)
    {
        await using var server = await Server.StartAsync();
        var client = server.Client;
        using var response = await PostAsync(client, outcome, path: outcome == "unauthenticated" ? McpEndpoints.Path : Probe);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await ErrorAsync(response));
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal(status == HttpStatusCode.ServiceUnavailable ? "1" : null, response.Headers.RetryAfter?.ToString());
    }

    [Fact]
    public async Task Admitted_requests_are_bounded_and_confined_to_the_workspace_origin()
    {
        await using var server = await Server.StartAsync();
        var client = server.Client;
        using var admitted = await PostAsync(client);
        Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        Assert.True(admitted.Headers.CacheControl!.NoStore);
        using var sameOrigin = await PostAsync(client, origin: "https://acme.corfedo.test");
        Assert.Equal(HttpStatusCode.OK, sameOrigin.StatusCode);
        using var oversized = await PostAsync(client, bytes: McpEndpoints.MaximumRequestBytes + 1);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        Assert.Equal("request_too_large", await ErrorAsync(oversized));
        Assert.True(oversized.Headers.CacheControl!.NoStore);
        foreach (var origin in new[] { "https://attacker.test", "http://acme.corfedo.test", "https://acme.corfedo.test/path" })
        {
            using var foreign = await PostAsync(client, origin: origin);
            Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
            Assert.Equal("invalid_origin", await ErrorAsync(foreign));
        }
    }

    [Fact]
    public async Task Requests_to_unlabelled_mcp_paths_skip_the_transport_rules()
    {
        await using var server = await Server.StartAsync();
        var client = server.Client;
        using var response = await PostAsync(client, origin: "https://attacker.test", path: "/mcp/other");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
    }
}
