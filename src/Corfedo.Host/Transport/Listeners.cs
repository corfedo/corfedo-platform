using System.Security.Cryptography.X509Certificates;
using Corfedo.Client.Transport;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Composition;
using Corfedo.Features.Fleet.Transport;
using Corfedo.Features.Indexing.Composition;
using Corfedo.Features.Indexing.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Host.Composition;
using Corfedo.Host.Roles;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Grpc.AspNetCore.Server;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;
using Corfedo.Contracts.Hosting;

namespace Corfedo.Host.Transport;

/// <summary>The public HTTP listener (<c>Kestrel:Endpoints:public</c>) of every process: ingress and health.</summary>
public sealed class PublicListener : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.KestrelEndpoint("public");
        CertificateFiles.Add(component, CertificateFile.Served, "Kestrel:Endpoints:public:Certificate:Path");
    }
}

/// <summary>
/// The HTTP/2 listener of exposed operations (<c>Kestrel:Endpoints:internal</c>), composed once per process that hosts an exposed owner.
/// Every call carries a workload token that <see cref="WorkloadTrust"/> admits. Over <c>https</c> the listener serves the current workload
/// certificate, selected per handshake; with <c>Workload:CallerAuthentication</c> <c>Certificate</c> (the default) it requires a workload
/// client certificate, to which the token must be bound, and with <c>Token</c> it requires none. An <c>http</c> listener requires <c>Token</c>
/// and <c>Workload:TransportProtectedExternally</c>, the operator's statement that a mesh or the network protects the hop. Operation routes
/// answer only on this listener, and it answers only operation routes.
/// </summary>
public sealed class InternalListener : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<Routing>().Requires<OperationInvocation>().Requires<OperationCatalogueComponent>().Requires<WorkloadIdentityFiles>();
        component.ReadsConfiguration(WorkloadSettingKeys.CallerAuthentication, required: false);
        component.ReadsConfiguration(WorkloadSettingKeys.TransportProtectedExternally, required: false);
        CertificateFiles.Add(component, CertificateFile.Served, WorkloadSettingKeys.Certificate);
        component.Services(services =>
        {
            services.AddSingleton(p => new WorkloadTrust(p.GetRequiredService<WorkloadCredentials>(), PlatformProfiles.Roles,
                WorkloadSettings.CallerAuthentication(p.GetRequiredService<IConfiguration>()), p.GetRequiredService<InvocationLifetimeOptions>(),
                p.GetRequiredService<TimeProvider>()));
            OperationEndpoint.Register(services);
            // HTTP/2 keep-alive limits are server-wide Kestrel options.
            services.Configure<KestrelServerOptions>(options =>
            {
                options.Limits.Http2.KeepAlivePingDelay = RemoteChannel.KeepAlivePingDelay;
                options.Limits.Http2.KeepAlivePingTimeout = RemoteChannel.KeepAlivePingTimeout;
            });
        });
        component.KestrelEndpoint("internal", InternalTls.Configure);
        component.Use(Stages.Internal, application => application.Use(OperationEndpoint.AdmitAsync));
        component.Endpoints(endpoints => endpoints.MapGrpcService<OperationEndpoint>());
        component.Check((services, _) =>
        {
            services.GetRequiredService<WorkloadTrust>();
            return Task.CompletedTask;
        });
    }
}

internal static class InternalTls
{
    private static readonly object Marker = new();

    internal static void Configure(EndpointConfiguration endpoint)
    {
        var services = endpoint.ListenOptions.ApplicationServices;
        var trust = services.GetRequiredService<WorkloadTrust>();

        if (endpoint.IsHttps)
        {
            var credentials = trust.Credentials;
            endpoint.HttpsOptions.ServerCertificate = null;
            // Kestrel requires a certificate source for an https endpoint; each handshake then serves the current identity's certificate
            // context, which carries its intermediates.
            endpoint.HttpsOptions.ServerCertificateSelector = (_, _) => credentials.Identity.Certificate;
            endpoint.HttpsOptions.OnAuthenticate = (_, options) =>
            {
                options.ServerCertificateSelectionCallback = null;
                options.ServerCertificate = null;
                options.ServerCertificateContext = credentials.Identity.TlsContext;
            };

            // A token bound to a client certificate needs that certificate on the connection.
            if (trust.Authentication == WorkloadCallerAuthentication.Certificate)
            {
                endpoint.HttpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                // The chain's extra store holds the intermediates the client sent.
                endpoint.HttpsOptions.ClientCertificateValidation = (certificate, chain, _) =>
                    trust.AdmitsConnection(certificate, chain?.ChainPolicy.ExtraStore ?? []);
            }
            else
                endpoint.HttpsOptions.ClientCertificateMode = ClientCertificateMode.NoCertificate;
        }
        else if (trust.Authentication == WorkloadCallerAuthentication.Certificate)
            throw new InvalidOperationException($"An http:// Kestrel:Endpoints:internal requires {WorkloadSettingKeys.CallerAuthentication} Token; Certificate requires https://.");
        else if (!WorkloadSettings.TransportProtectedExternally(services.GetRequiredService<IConfiguration>()))
            throw new InvalidOperationException($"An http:// Kestrel:Endpoints:internal requires {WorkloadSettingKeys.TransportProtectedExternally} true.");

        endpoint.ListenOptions.Protocols = HttpProtocols.Http2;
        endpoint.ListenOptions.Use(next => connection =>
        {
            connection.Items[Marker] = true;
            return next(connection);
        });
    }

    internal static bool IsInternal(HttpContext http) => http.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(Marker) == true;
}

/// <summary>
/// The optional browser HTTPS listener of Web and the issuer (<see cref="BrowserHttpsOptions"/>). It is configured in code because a Kestrel
/// endpoint requirement is never optional; its certificate is a DI-owned resource loaded when Kestrel is configured.
/// </summary>
public sealed class BrowserHttps : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Settings<BrowserHttpsOptions>();
        CertificateFiles.Add(component, CertificateFile.Served, "Browser:Https:Certificate");
        component.Services(services => services.AddSingleton<BrowserHttpsListener>()
            .AddSingleton<IConfigureOptions<KestrelServerOptions>>(p => p.GetRequiredService<BrowserHttpsListener>()));
    }
}

internal sealed class BrowserHttpsListener(BrowserHttpsOptions https) : IConfigureOptions<KestrelServerOptions>, IDisposable
{
    private X509Certificate2? _certificate;

    public void Configure(KestrelServerOptions options)
    {
        if (https.Port is not { } port) return;
        _certificate ??= X509Certificate2.CreateFromPemFile(https.Certificate!, https.Key!);
        // The HTTPS options are complete, so this overload does not load Kestrel's configuration loader: the overloads that build HTTPS options
        // load whichever loader is current, which binds the named endpoints without the callbacks of the components that own them.
        options.ListenAnyIP(port, listen => listen.UseHttps(new HttpsConnectionAdapterOptions { ServerCertificate = _certificate }));
    }

    public void Dispose() => _certificate?.Dispose();
}

/// <summary>
/// The engine listener of Control (<c>Kestrel:Endpoints:engine</c>): HTTPS over HTTP/2 with mutual TLS, and the engine gRPC services of Control's
/// fleet and indexing. It serves the current workload certificate, selected per handshake, and requires a client certificate that is an engine
/// identity (<see cref="EngineIdentity"/>) under the CA bundle; <see cref="EngineCallAuthentication"/> matches it to each call's node. Its
/// connections carry the engine listener marker, which engine call authentication requires, and it answers only the engine services' routes.
/// <c>Workload:CallerAuthentication</c> and <c>Workload:TransportProtectedExternally</c> do not apply to it.
/// </summary>
public sealed class EngineListener : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<Routing>().Requires<WorkloadIdentityFiles>().Requires<ControlFleet>().Requires<ControlIndexing>();
        CertificateFiles.Add(component, CertificateFile.Served, WorkloadSettingKeys.Certificate);
        component.Services(services => services.AddGrpc().Services.AddSingleton<EngineCallAuthentication>());
        component.KestrelEndpoint("engine", Configure);
        component.Use(Stages.Internal, application => application.Use(AdmitAsync));
        component.Endpoints(endpoints =>
        {
            endpoints.MapGrpcService<EngineLifecycleEndpoint>();
            endpoints.MapGrpcService<BuildCoordinatorEndpoint>();
            endpoints.MapGrpcService<EngineFleetEndpoint>();
        });
    }

    private static void Configure(EndpointConfiguration endpoint)
    {
        if (!endpoint.IsHttps)
            throw new InvalidOperationException("Kestrel:Endpoints:engine must be an https:// endpoint.");

        var services = endpoint.ListenOptions.ApplicationServices;
        var credentials = services.GetRequiredService<WorkloadCredentials>();
        var time = services.GetRequiredService<TimeProvider>();

        endpoint.HttpsOptions.ServerCertificate = null;
        // Kestrel requires a certificate source for an https endpoint; each handshake then serves the current identity's certificate context.
        endpoint.HttpsOptions.ServerCertificateSelector = (_, _) => credentials.Identity.Certificate;
        endpoint.HttpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
        // The chain's extra store holds the intermediates the client sent; they stay with the certificate for the checks after a CA bundle change.
        endpoint.HttpsOptions.ClientCertificateValidation = (certificate, chain, _) =>
        {
            X509Certificate2[] intermediates =
                [.. (chain?.ChainPolicy.ExtraStore ?? []).Select(x => X509CertificateLoader.LoadCertificate(x.RawData))];
            if (EngineIdentity.Verify(credentials, certificate, intermediates, WorkloadCertificates.ClientAuthentication, time.GetUtcNow(),
                    out string? _) is null)
                return false;

            EngineListenerMarker.KeepIntermediates(certificate, intermediates);
            return true;
        };
        endpoint.HttpsOptions.OnAuthenticate = (_, options) =>
        {
            options.ServerCertificateSelectionCallback = null;
            options.ServerCertificate = null;
            options.ServerCertificateContext = credentials.Identity.TlsContext;
        };

        endpoint.ListenOptions.Protocols = HttpProtocols.Http2;
        endpoint.ListenOptions.Use(next => connection =>
        {
            EngineListenerMarker.Mark(connection.Items);
            return next(connection);
        });
    }

    private static readonly Type[] Services = [typeof(EngineLifecycleEndpoint), typeof(BuildCoordinatorEndpoint), typeof(EngineFleetEndpoint)];

    /// <summary>Rejects other routes on the engine listener before the body is read; the routing stage has selected the endpoint.</summary>
    public static Task AdmitAsync(HttpContext http, RequestDelegate next)
    {
        if (!EngineListenerMarker.IsEngine(http)
            || (http.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>()?.ServiceType is { } service && Services.Contains(service)))
            return next(http);
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }
}
