using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Testing.Hosting.Identity.OAuth;

/// <summary>
/// An HTTPS origin on loopback with a certificate trusted only by the issuer under test. The certificate also names
/// <see cref="ResolvedHost"/>, a host name that only a test resolver maps to this server.
/// </summary>
public sealed class ClientMetadataDocumentServer : IAsyncDisposable
{
    public const string ResolvedHost = "client-metadata.test";

    private readonly ConcurrentDictionary<string, Func<HttpContext, Task>> _responses = new();
    private readonly ConcurrentDictionary<string, int> _requests = new();
    private WebApplication _app = null!;
    public X509Certificate2 Certificate { get; private set; } = null!;
    public Uri Origin { get; private set; } = null!;
    public int Port { get; private set; }

    public static async Task<ClientMetadataDocumentServer> StartAsync()
    {
        var server = new ClientMetadataDocumentServer();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddDnsName(ResolvedHost);
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
        server.Certificate = X509CertificateLoader.LoadCertificate(created.RawData);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        server._app = builder.Build();
        server._app.Run(context =>
        {
            var name = context.Request.Path.Value!.TrimStart('/').Replace("clients/", "").Replace(".json", "");
            server._requests.AddOrUpdate(name, 1, (_, count) => count + 1);
            if (server._responses.TryGetValue(name, out var respond)) return respond(context);
            context.Response.StatusCode = 404;
            return Task.CompletedTask;
        });
        await server._app.StartAsync();
        var address = new Uri(server._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        server.Port = address.Port;
        server.Origin = new Uri($"https://localhost:{address.Port}/");
        return server;
    }

    public string Url(string name, string host = "localhost") => $"https://{host}:{Port}/clients/{name}.json";
    public int Requests(string name) => _requests.GetValueOrDefault(name);
    public void Serve(string name, Func<HttpContext, Task> respond) => _responses[name] = respond;
    public void Serve(string name, object document, int maxAge = 300) => _responses[name] = context =>
    {
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = $"public, max-age={maxAge}";
        return context.Response.WriteAsync(JsonSerializer.Serialize(document));
    };

    public async ValueTask DisposeAsync() { await _app.StopAsync(); await _app.DisposeAsync(); Certificate.Dispose(); }
}
