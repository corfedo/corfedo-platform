using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Hosting;
using Corfedo.Testing.Transport;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Host.Tests.Transport;

/// <summary>
/// The listeners a serving profile composes, served by the profile's Kestrel server: the engine listener answers HTTP/2 only and marks its
/// connections, the internal listener requires a trusted client certificate, and the browser listener serves HTTPS. The probe application stands in
/// for the request pipeline, so the server starts without the database the hosted services need.
/// </summary>
public sealed class ListenerCompositionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("corfedo-listeners-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    [Theory]
    [InlineData("combined")] [InlineData("control")]
    public async Task Every_composed_listener_applies_its_endpoint_policy(string profile)
    {
        var cancellation = TestContext.Current.CancellationToken;
        ServingProfiles.WriteFiles(_directory);
        var builder = ServingProfiles.Builder(_directory, profile);
        var ports = new Dictionary<string, int>();
        var listeners = new Dictionary<string, string?>();
        foreach (var name in new[] { "public", "internal", "engine" })
        {
            if (builder.Configuration[$"Kestrel:Endpoints:{name}:Url"] is not { } url) continue;
            ports[name] = FreePort();
            listeners[$"Kestrel:Endpoints:{name}:Url"] = new UriBuilder(url) { Port = ports[name] }.Uri.ToString();
        }
        var browser = profile == "combined";
        if (browser)
        {
            ports["browser"] = FreePort();
            listeners["Browser:Https:Port"] = ports["browser"].ToString();
            listeners["Browser:Https:Certificate"] = Path.Combine(_directory, "engine.crt");
            listeners["Browser:Https:Key"] = Path.Combine(_directory, "engine.key");
        }
        builder.Configuration.AddInMemoryCollection(listeners);
        PlatformHost.Configure(builder, profile);
        await using var app = builder.Build();
        var server = app.Services.GetRequiredService<IServer>();
        await server.StartAsync(new Probe(), cancellation);
        try
        {
            // The engine listener requires an engine node's certificate; the internal listener refuses one.
            using var certificates = new TestCertificates(); using var node = certificates.IssueEngine("indexer", "dev-indexer");
            Assert.Contains("engine", ports.Keys);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => GetAsync(ports["engine"], HttpVersion.Version11, node, cancellation));
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => GetAsync(ports["engine"], HttpVersion.Version20, null, cancellation));
            Assert.Equal("engine", await GetAsync(ports["engine"], HttpVersion.Version20, node, cancellation));

            if (ports.TryGetValue("internal", out var @internal))
            {
                await Assert.ThrowsAnyAsync<HttpRequestException>(() => GetAsync(@internal, HttpVersion.Version20, null, cancellation));
                await Assert.ThrowsAnyAsync<HttpRequestException>(() => GetAsync(@internal, HttpVersion.Version20, node, cancellation));
                using var workload = X509Certificate2.CreateFromPemFile(Path.Combine(_directory, "workload-web.crt"), Path.Combine(_directory, "workload-web.key"));
                Assert.Equal("other", await GetAsync(@internal, HttpVersion.Version20, workload, cancellation));
            }

            if (browser) Assert.Equal("other", await GetAsync(ports["browser"], HttpVersion.Version11, null, cancellation));
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<string> GetAsync(int port, Version version, X509Certificate2? client, CancellationToken cancellation)
    {
        var tls = new SslClientAuthenticationOptions
        {
            // The probe checks the listener's policy, not the server certificate's name.
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
            EnabledSslProtocols = SslProtocols.None
        };
        if (client is not null) tls.ClientCertificates = [client];
        using var handler = new SocketsHttpHandler { SslOptions = tls };
        using var http = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{port}/") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using var response = await http.SendAsync(request, cancellation);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellation);
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    /// <summary>Answers every request with whether its connection carries the engine listener marker.</summary>
    private sealed class Probe : IHttpApplication<HttpContext>
    {
        public HttpContext CreateContext(IFeatureCollection contextFeatures) => new DefaultHttpContext(contextFeatures);

        public Task ProcessRequestAsync(HttpContext context) => context.Response.WriteAsync(EngineListenerMarker.IsEngine(context) ? "engine" : "other");

        public void DisposeContext(HttpContext context, Exception? exception) { }
    }
}
