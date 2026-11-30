using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Corfedo.Testing.Transport;

public sealed class HttpsTestServer(WebApplication application, Uri address) : IAsyncDisposable
{
    public WebApplication Application { get; } = application;
    public Uri Address { get; } = address;

    public static async Task<HttpsTestServer> StartAsync(TestCertificates certificates, Func<X509Certificate2, bool>? trust,
        Action<WebApplicationBuilder> configure, Action<WebApplication> map, IPAddress? listenAddress = null, X509Certificate2? serverCertificate = null)
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Logging.ClearProviders();
        builder.Host.UseDefaultServiceProvider(options => { options.ValidateScopes = true; options.ValidateOnBuild = true; });
        builder.WebHost.ConfigureKestrel(options => options.Listen(listenAddress ?? IPAddress.Loopback, 0, listen =>
        {
            listen.Protocols = trust is null ? HttpProtocols.Http1AndHttp2 : HttpProtocols.Http2;
            listen.UseHttps(https =>
            {
                https.ServerCertificate = serverCertificate ?? certificates.Server;
                https.ClientCertificateMode = trust is null ? ClientCertificateMode.NoCertificate : ClientCertificateMode.RequireCertificate;
                if (trust is not null) https.ClientCertificateValidation = (certificate, _, _) => trust(certificate);
            });
        }));
        if (trust is not null) builder.Services.AddGrpc();
        configure(builder);
        var app = builder.Build();
        try
        {
            app.Use(async (_, next) =>
            {
                using var request = Corfedo.Testing.Postgres.DatabaseCommandCapture.BeginRequest();
                await next();
            });
            map(app);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await app.StartAsync(startup.Token);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new(app, new UriBuilder(address) { Host = "localhost" }.Uri);
        }
        catch { await app.DisposeAsync(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await Application.StopAsync(shutdown.Token); }
        finally { await Application.DisposeAsync(); }
    }
}
