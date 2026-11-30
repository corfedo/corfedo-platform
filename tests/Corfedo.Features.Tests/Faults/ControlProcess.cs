using Corfedo.Testing.Postgres;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Features.Fleet;
using Corfedo.Features.Sources.Forge;
using Corfedo.Troupe.Testing;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ForgeAdaptersComponent = Corfedo.Features.Sources.Forge.Composition.ForgeAdapters;

namespace Corfedo.Features.Tests.Faults;

/// <summary>
/// The Control process of a fault probe: Control's components composed as a slice within the <c>control</c> profile over the probe's database,
/// artifact storage and forge, with the parent's product secret key. The product context runs over <c>connection</c> with the probe's
/// interceptors; Corfedo Work uses the same database without its application name, so the parent tells product sessions apart, and without a
/// network fault that <c>connection</c> passes through.
/// </summary>
internal sealed class ControlProcess : IAsyncDisposable
{
    private readonly ProfileFiles _files;
    private readonly X509Certificate2? _forgeRoot;

    private ControlProcess(ProfileFiles files, X509Certificate2? forgeRoot) => (_files, _forgeRoot) = (files, forgeRoot);

    public IHost Host { get; private set; } = null!;
    public IServiceProvider Services => Host.Services;
    /// <summary>The engine listener's address, on a loopback port.</summary>
    public Uri Address { get; private set; } = null!;
    /// <summary>The root of the engine listener's certificate.</summary>
    public string RootCertificate => _files.RootCertificate;

    /// <summary>
    /// Starts the process. <paramref name="listener"/> serves the engine listener, <paramref name="fleet"/> runs the fleet loops,
    /// <paramref name="policy"/> is the fleet policy, <paramref name="configure"/> adds test-owned services.
    /// </summary>
    public static async Task<ControlProcess> StartAsync(string connection, EngineArtifactSettings storage, ForgeProcessConfiguration? forge = null,
        IEnumerable<IInterceptor>? interceptors = null, bool listener = false, bool fleet = false, string? authentication = null, string? containerHost = null,
        IReadOnlyDictionary<string, string?>? configuration = null, Action<IHostApplicationBuilder>? configure = null, FleetPolicy? policy = null)
    {
        var files = new ProfileFiles(serverDnsName: containerHost);
        X509Certificate2? root = forge is null ? null : X509Certificate2.CreateFromPem(forge.RootCertificate);
        var process = new ControlProcess(files, root);
        try
        {
            if (forge is not null) files.ActivateSecretKey("forge-test", Convert.FromBase64String(forge.EncryptionKey));
            // The configured runtime connection reaches the database where the authentication connection does, so Corfedo Work stays out of a
            // fault the probe's connection carries.
            var direct = new Npgsql.NpgsqlConnectionStringBuilder(connection) { ApplicationName = "" };
            if (authentication is not null)
            {
                var engines = new Npgsql.NpgsqlConnectionStringBuilder(authentication);
                (direct.Host, direct.Port) = (engines.Host, engines.Port);
            }
            var unobserved = direct.ConnectionString;
            var values = EngineControlFixture.Configuration(files, unobserved, authentication ?? unobserved, storage, policy, configuration);
            values["Kestrel:Endpoints:engine:Url"] = $"https://{(containerHost is null ? "127.0.0.1" : "0.0.0.0")}:0";
            void Overrides(IHostApplicationBuilder builder, Corfedo.Troupe.CompositionManifest _)
            {
                builder.InterceptProductDatabase([new ProductSessionRoute(connection), .. interceptors ?? []]);
                if (forge is not null)
                {
                    var origins = new ForgeOrigins((_, _) => forge.ApiOrigin);
                    builder.ReplaceForTest<ForgeOrigins>(ProfileHost.Owner, ServiceDescriptor.Singleton(origins));
                    builder.TrustHttpClient<ForgeAdaptersComponent, ForgeHttp>(root!);
                }
                configure?.Invoke(builder);
            }
            var components = EngineControlFixture.Components(listener: listener, fleet: fleet);
            process.Host = listener ? ProfileHost.BuildWebSlice("control", components, values, Overrides) : ProfileHost.BuildSlice("control", components, values, Overrides);
            await process.Host.StartAsync();
            if (listener) process.Address = process.Host.ListenerAddress(Uri.UriSchemeHttps);
            return process;
        }
        catch
        {
            await process.DisposeAsync();
            throw;
        }
    }

    private bool _disposed;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (Host is not null)
        {
            try { await Host.StopAsync(); }
            finally
            {
                if (Host is IAsyncDisposable disposable) await disposable.DisposeAsync();
                else Host.Dispose();
            }
        }
        _forgeRoot?.Dispose();
        _files.Dispose();
    }
}
