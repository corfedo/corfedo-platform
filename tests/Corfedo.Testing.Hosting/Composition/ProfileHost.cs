using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Configuration;
using System.Net.Sockets;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Host.Commands;
using Corfedo.Host.Composition;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Transport;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Corfedo.Troupe.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Corfedo.Testing.Hosting.Composition;

/// <summary>
/// A declared serving profile composed in process as <c>serve</c> composes it (<see cref="PlatformHost.Configure"/>), with in-memory
/// configuration, test-owned overrides applied before the composition is finalized, and the pipeline applied by <c>UseComposition</c>; or a slice
/// of the components a test exercises within a declared profile.
/// </summary>
public static class ProfileHost
{
    /// <summary>The owner name of the overrides the profile host fixtures record: <c>test:profile</c> in the manifest.</summary>
    public const string Owner = "profile";

    /// <summary>
    /// Composes <paramref name="profile"/> with the values of <paramref name="configuration"/> whose keys lie in a section the profile reads,
    /// applies <paramref name="overrides"/>, maps the test's application endpoints (<paramref name="map"/>) before <c>UseComposition</c> and
    /// starts the host. The environment is Production, as in a deployment, unless <paramref name="environment"/> names another, such as
    /// Development for a test of the platform's development-only settings.
    /// </summary>
    public static async Task<WebApplication> StartAsync(string profile, IReadOnlyDictionary<string, string?> configuration,
        Action<IHostApplicationBuilder>? overrides = null, Action<WebApplication>? map = null, string? environment = null)
    {
        var app = Build(profile, configuration, overrides is null ? null : (builder, _) => overrides(builder), map, environment);
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await app.StartAsync(startup.Token);
            return app;
        }
        catch { await app.DisposeAsync(); throw; }
    }

    /// <summary>Composes <paramref name="profile"/> as <see cref="StartAsync"/> does and applies the pipeline, without starting the host.</summary>
    public static WebApplication Build(string profile, IReadOnlyDictionary<string, string?> configuration,
        Action<IHostApplicationBuilder>? overrides = null, Action<WebApplication>? map = null, string? environment = null) =>
        Build(profile, configuration, overrides is null ? null : (builder, _) => overrides(builder), map, environment);

    /// <summary>
    /// Composes <paramref name="profile"/> as <see cref="StartAsync"/> does, without starting the host; the overrides also read the composed manifest.
    /// The container validates scopes and its registrations when built.
    /// </summary>
    public static WebApplication Build(string profile, IReadOnlyDictionary<string, string?> configuration,
        Action<IHostApplicationBuilder, CompositionManifest>? overrides, Action<WebApplication>? map, string? environment = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [], EnvironmentName = environment ?? Environments.Production, ApplicationName = typeof(PlatformHost).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        if (Environment.GetEnvironmentVariable("CORFEDO_TEST_CONSOLE_LOG") is not null) builder.Logging.AddConsole();
        // A source, not indexer writes: composition replaces the environment source, which rebuilds the providers.
        builder.Configuration.AddInMemoryCollection(Within(profile, WithIdentity(profile, configuration)));
        var manifest = PlatformHost.Configure(builder, profile);
        overrides?.Invoke(builder, manifest);
        var app = builder.Build();
        try
        {
            map?.Invoke(app);
            app.UseComposition();
            return app;
        }
        catch { ((IDisposable)app).Dispose(); throw; }
    }

    /// <summary>
    /// Composes the components that <paramref name="root"/> requires, a slice within the declared <paramref name="profile"/>, on a host without
    /// listeners, with the values of <paramref name="configuration"/> whose keys lie in a section the slice's components read, the platform's
    /// adapters and <paramref name="overrides"/> applied before the composition is finalized; a key the test requested outside those sections
    /// fails (<see cref="ProfileValues.Requested"/>). The host is built, not started. The environment is Production unless
    /// <paramref name="environment"/> names another.
    /// </summary>
    public static IHost BuildSlice(string profile, Action<IRoleBuilder> root, IReadOnlyDictionary<string, string?> configuration,
        Action<IHostApplicationBuilder, CompositionManifest>? overrides = null, string? environment = null)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [], EnvironmentName = environment ?? Environments.Production, ApplicationName = typeof(PlatformHost).Assembly.GetName().Name
        });
        ComposeSlice(builder, profile, root, configuration, overrides);
        return builder.Build();
    }

    /// <summary>
    /// Composes a slice within <paramref name="profile"/> as <see cref="BuildSlice"/> does on a web host, maps the test's application endpoints
    /// (<paramref name="map"/>) before <c>UseComposition</c> and applies the pipeline, for a slice whose components serve listeners.
    /// </summary>
    public static WebApplication BuildWebSlice(string profile, Action<IRoleBuilder> root, IReadOnlyDictionary<string, string?> configuration,
        Action<IHostApplicationBuilder, CompositionManifest>? overrides = null, Action<WebApplication>? map = null, string? environment = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [], EnvironmentName = environment ?? Environments.Production, ApplicationName = typeof(PlatformHost).Assembly.GetName().Name
        });
        ComposeSlice(builder, profile, root, configuration, overrides);
        var app = builder.Build();
        try
        {
            map?.Invoke(app);
            app.UseComposition();
            return app;
        }
        catch { ((IDisposable)app).Dispose(); throw; }
    }

    private static void ComposeSlice(IHostApplicationBuilder builder, string profile, Action<IRoleBuilder> root,
        IReadOnlyDictionary<string, string?> configuration, Action<IHostApplicationBuilder, CompositionManifest>? overrides)
    {
        builder.Logging.ClearProviders();
        if (Environment.GetEnvironmentVariable("CORFEDO_TEST_CONSOLE_LOG") is not null) builder.Logging.AddConsole();
        var sections = SliceSections(profile, root);
        if (configuration is ProfileValues { Requested: var requested } && requested.FirstOrDefault(key => !Within(sections, key)) is { } unread)
            throw new InvalidOperationException($"The slice within profile {profile} reads no section that holds the test's configuration key {unread}.");
        builder.Configuration.AddInMemoryCollection(WithIdentity(profile, configuration).Where(value => Within(sections, value.Key)));
        var manifest = builder.ComposeForTest<PlatformComposition>(root, Owner, withinProfile: profile);
        PlatformHost.ApplyAdapters(builder, manifest);
        overrides?.Invoke(builder, manifest);
    }

    // The values with the profile files' workload certificate of the profile, unless the values name one.
    private static IReadOnlyDictionary<string, string?> WithIdentity(string profile, IReadOnlyDictionary<string, string?> configuration)
    {
        if (configuration is not ProfileValues { Files: { } files } values || values.ContainsKey(Corfedo.Runtime.Security.WorkloadSettingKeys.Certificate)) return configuration;
        var identified = new ProfileValues(values) { Files = files };
        identified.Requested.UnionWith(values.Requested);
        foreach (var (key, value) in files.Identity(profile)) identified[key] = value;
        return identified;
    }

    // The values whose keys lie in a section that the profile reads; a key the test requested outside them fails, since the profile would never
    // read it.
    private static IEnumerable<KeyValuePair<string, string?>> Within(string profile, IReadOnlyDictionary<string, string?> configuration)
    {
        var sections = ProfileSections.GetOrAdd(profile, static profile =>
            DescribeConfigurationCommand.Unconfigured(profile).Select(read => read.Section).ToFrozenSet(StringComparer.Ordinal));
        if (configuration is ProfileValues { Requested: var requested } && requested.FirstOrDefault(key => !Within(sections, key)) is { } unread)
            throw new InvalidOperationException($"Profile {profile} reads no section that holds the test's configuration key {unread}.");
        return configuration.Where(value => Within(sections, value.Key));
    }

    private static bool Within(IReadOnlySet<string> sections, string key) =>
        sections.Any(section => key == section || key.StartsWith(section + ":", StringComparison.Ordinal));

    // A composition without configuration costs a few hundred milliseconds. Its sections depend only on the profile and, for a slice that is
    // one static method, on that method, so those are computed once. A static slice method composes from its argument alone; a lambda or
    // closure slice can select components from captured values and is composed each time.
    private static readonly ConcurrentDictionary<string, FrozenSet<string>> ProfileSections = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string Profile, MethodInfo Slice), FrozenSet<string>> SlicesSections = new();

    // The sections a slice reads and the Kestrel endpoints it requests, from its composition without configuration.
    private static FrozenSet<string> SliceSections(string profile, Action<IRoleBuilder> root) =>
        root.Target is null && root.Method.IsStatic && root.GetInvocationList().Length == 1
            ? SlicesSections.GetOrAdd((profile, root.Method), _ => ComposeSliceSections(profile, root))
            : ComposeSliceSections(profile, root);

    private static FrozenSet<string> ComposeSliceSections(string profile, Action<IRoleBuilder> root)
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Logging.ClearProviders();
        ((IConfigurationBuilder)builder.Configuration).Sources.Clear();
        CompositionManifest manifest;
        try { manifest = builder.ComposeForTest<PlatformComposition>(root, Owner, withinProfile: profile); }
        catch (CompositionException failure) when (failure.Manifest is { } failed) { manifest = failed; }
        var endpoints = builder.AspNetComposition()?.KestrelEndpoints.Select(endpoint => "Kestrel:Endpoints:" + endpoint.Name) ?? [];
        return manifest.Configuration.Select(read => read.Section).Concat(endpoints).ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The values every profile host reads, with the fixture's <paramref name="defaults"/> and the test's <paramref name="configuration"/> on top:
    /// workspace hosts of <paramref name="hosting"/> behind the loopback proxy, the <paramref name="files"/>, the product and authentication
    /// connections, the product database's disk storage root (<see cref="Corfedo.Testing.Postgres.PostgresDatabase.StorageRootOf"/>), the
    /// public, internal and engine listeners on loopback ports that Kestrel picks when it binds (<see cref="ListenerAddress"/>), the change feed
    /// polling every 50 ms and a forge budget within the default unary lifetime. A profile host fails for a key of
    /// <paramref name="configuration"/> that no section of its profile holds (<see cref="ProfileValues.Requested"/>).
    /// A list that <paramref name="defaults"/> or <paramref name="configuration"/> sets replaces the default list as a whole.
    /// </summary>
    public static ProfileValues Configuration(ProfileFiles files, HostingOptions hosting, string corfedo, string? authentication,
        IReadOnlyDictionary<string, string?>? configuration = null, IReadOnlyDictionary<string, string?>? defaults = null)
    {
        var values = new ProfileValues(files.Configuration())
        {
            Files = files,
            // Every process over a database uses that database's storage root, the target its storage claim names.
            ["Storage:Disk:Root"] = Corfedo.Testing.Postgres.PostgresDatabase.StorageRootOf(corfedo),
            ["ConnectionStrings:Corfedo"] = corfedo, ["ConnectionStrings:Authentication"] = authentication,
            ["Hosting:Mode"] = hosting.Mode.ToString(), ["Hosting:BaseDomain"] = hosting.BaseDomain,
            ["Hosting:FinderOrigin"] = hosting.FinderOrigin?.AbsoluteUri, ["ChangeFeed:PollInterval"] = "00:00:00.050",
            // A composed Gateway's forge budget stays within the default unary lifetime, which the tests' own Gateways admit.
            ["Sources:Forge:Execution:RequestTimeout"] = "00:00:05", ["Sources:Forge:Execution:OperationBudget"] = "00:00:25",
            // Kestrel picks each port when it binds, so no other socket can take it first; ListenerAddress reads it after start.
            ["Kestrel:Endpoints:public:Url"] = "http://127.0.0.1:0", ["Kestrel:Endpoints:internal:Url"] = "https://127.0.0.1:0",
            ["Kestrel:Endpoints:engine:Url"] = "https://127.0.0.1:0"
        };
        for (var index = 0; index < hosting.TrustedProxies.Count; index++) values[$"Hosting:TrustedProxies:{index}"] = hosting.TrustedProxies[index];
        Overlay(values, defaults);
        Overlay(values, configuration);
        values.Requested.UnionWith(configuration?.Keys ?? []);
        return values;
    }

    private static void Overlay(Dictionary<string, string?> values, IReadOnlyDictionary<string, string?>? overlay)
    {
        foreach (var list in (overlay?.Keys ?? []).Where(key => int.TryParse(key[(key.LastIndexOf(':') + 1)..], out _))
                     .Select(key => key[..(key.LastIndexOf(':') + 1)]).Distinct().ToArray())
            foreach (var key in values.Keys.Where(key => key.StartsWith(list, StringComparison.Ordinal)).ToArray()) values.Remove(key);
        foreach (var (key, value) in overlay ?? new Dictionary<string, string?>()) values[key] = value;
    }

    /// <summary>
    /// The configuration values that bind <paramref name="settings"/> under its section: each public settable property with a value, in the
    /// invariant format the configuration binder reads, list items by index.
    /// </summary>
    public static Dictionary<string, string?> Values<T>(T settings) where T : ISettings
    {
        var values = new Dictionary<string, string?>();
        foreach (var property in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.CanWrite))
        {
            var value = property.GetValue(settings);
            if (value is null) continue;
            var key = T.Section + ":" + property.Name;
            if (value is System.Collections.IDictionary map)
                foreach (System.Collections.DictionaryEntry entry in map) values[$"{key}:{Format(entry.Key)}"] = Format(entry.Value);
            else if (value is System.Collections.IEnumerable items and not string)
            {
                var index = 0;
                foreach (var item in items) values[$"{key}:{index++}"] = Format(item);
            }
            else values[key] = Format(value);
        }
        return values;
    }

    private static string? Format(object? value) => value switch
    {
        null => null, TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture), Uri uri => uri.OriginalString,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture), _ => value.ToString()
    };

    /// <summary>
    /// The address of the started <paramref name="host"/>'s only <paramref name="scheme"/> listener outside the ports in <paramref name="except"/>,
    /// with <paramref name="name"/> as the host, which the profile files' certificate covers.
    /// </summary>
    public static Uri ListenerAddress(this IHost host, string scheme, string name = "localhost", params int[] except)
    {
        var ports = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Select(address => new Uri(address))
            .Where(address => address.Scheme == scheme && !except.Contains(address.Port)).Select(address => address.Port).Distinct().ToArray();
        if (ports.Length != 1) throw new InvalidOperationException($"The host serves {ports.Length} {scheme} listeners; one was expected.");
        return new UriBuilder(scheme, name, ports[0]).Uri;
    }

    /// <summary>
    /// Starts a host whose configuration names its listener's port before composition, as a setting that requires a port does: <paramref name="start"/>
    /// composes and starts it on a port free when probed, and composes again on a fresh port when another socket took it before Kestrel bound.
    /// </summary>
    public static async Task<T> StartOnFreePortAsync<T>(Func<int, Task<T>> start)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await start(FreePort()); }
            catch (IOException failure) when (failure.InnerException is AddressInUseException && attempt < 5) { }
        }
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    /// <summary>
    /// Adds <paramref name="interceptors"/> to the product context's options as the composed process builds them: over its pooled product data
    /// source, with change feed signals.
    /// </summary>
    public static void InterceptProductDatabase(this IHostApplicationBuilder builder, params IInterceptor[] interceptors) =>
        builder.ReplaceForTest<DbContextOptions<CorfedoDbContext>>(Owner, ServiceDescriptor.Singleton<DbContextOptions<CorfedoDbContext>>(provider =>
            new DbContextOptionsBuilder<CorfedoDbContext>(provider.GetRequiredService<Corfedo.Runtime.Changes.ChangeFeedSignals>()
                .Apply(ProductDatabaseOptions.Create(provider.GetRequiredService<DatabasePools>().Product))).AddInterceptors(interceptors).Options));

    /// <summary>
    /// Builds the product context over the configured connection string instead of the pooled product data source, with change feed signals and
    /// <paramref name="interceptors"/>, so that an interceptor may open its sessions on another connection: an unpooled observed one or a route
    /// through a network fault (<see cref="Corfedo.Testing.Postgres.ProductSessionRoute"/>).
    /// </summary>
    public static void RouteProductDatabase(this IHostApplicationBuilder builder, params IInterceptor[] interceptors) =>
        builder.ReplaceForTest<DbContextOptions<CorfedoDbContext>>(Owner, ServiceDescriptor.Singleton<DbContextOptions<CorfedoDbContext>>(provider =>
            new DbContextOptionsBuilder<CorfedoDbContext>(provider.GetRequiredService<Corfedo.Runtime.Changes.ChangeFeedSignals>()
                .Apply(ProductDatabaseOptions.Create(provider.GetRequiredService<DatabaseConnections>().Corfedo.ConnectionString)))
                .AddInterceptors(interceptors).Options));

    /// <summary>Replaces <paramref name="caller"/>'s Gateway client, for a caller whose owners the test hosts itself.</summary>
    public static void ReplaceGateway(this IHostApplicationBuilder builder, PlatformRole caller, IGateway gateway) =>
        builder.ReplaceForTest<IGateway>(Owner, ServiceDescriptor.KeyedSingleton<IGateway>(caller, gateway), caller);

    /// <summary>
    /// Sends the typed HTTP client <typeparamref name="TClient"/>'s requests through <paramref name="handler"/>, for a client of an external service that
    /// a test fake serves: replaces <typeparamref name="TComponent"/>'s configuration of the client's primary handler.
    /// </summary>
    public static void RouteHttpClient<TComponent, TClient>(this IHostApplicationBuilder builder, Func<HttpMessageHandler> handler)
        where TComponent : IComponent =>
        builder.ReplacePrimaryHandler<TComponent, TClient>((_, options) => options.HttpMessageHandlerBuilderActions.Add(handlers => handlers.PrimaryHandler = handler()));

    /// <summary>
    /// Makes <typeparamref name="TComponent"/>'s primary handler of the typed HTTP client <typeparamref name="TClient"/> trust <paramref name="root"/>, which
    /// issued the certificate of the external service a test fake serves: replaces the component's configuration of the primary handler with one that
    /// applies it and then sets the handler's server certificate validation, so the client's registration, lifetime and other handler settings stay the
    /// component's. It fails when that handler is not a <see cref="SocketsHttpHandler"/>.
    /// </summary>
    public static void TrustHttpClient<TComponent, TClient>(this IHostApplicationBuilder builder, X509Certificate2 root) where TComponent : IComponent =>
        builder.ReplacePrimaryHandler<TComponent, TClient>((component, options) =>
        {
            component.Action?.Invoke(options);
            options.HttpMessageHandlerBuilderActions.Add(handlers =>
            {
                var handler = handlers.PrimaryHandler as SocketsHttpHandler
                    ?? throw new InvalidOperationException($"The primary handler of {typeof(TClient).Name} is not the component's SocketsHttpHandler.");
                handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => TestCertificates.Trusts(root, certificate, errors);
            });
        });

    /// <summary>
    /// Replaces the one configuration of <typeparamref name="TClient"/>'s factory options that <typeparamref name="TComponent"/> registered to set the
    /// primary handler: of the component's named configurations of the client, the one whose handler builder actions set it, as opposed to those that
    /// add delegating handlers. <paramref name="configure"/> receives the replaced configuration.
    /// </summary>
    private static void ReplacePrimaryHandler<TComponent, TClient>(this IHostApplicationBuilder builder,
        Action<ConfigureNamedOptions<HttpClientFactoryOptions>, HttpClientFactoryOptions> configure) where TComponent : IComponent
    {
        var name = typeof(TClient).Name;
        ConfigureNamedOptions<HttpClientFactoryOptions>? primary = null;
        builder.ReplaceForTest<IConfigureOptions<HttpClientFactoryOptions>>(Owner,
            ServiceDescriptor.Singleton<IConfigureOptions<HttpClientFactoryOptions>>(
                new ConfigureNamedOptions<HttpClientFactoryOptions>(name, options => configure(primary!, options))),
            typeof(TComponent),
            descriptor =>
            {
                if (descriptor.ImplementationInstance is not ConfigureNamedOptions<HttpClientFactoryOptions> candidate || candidate.Name != name) return false;
                var probe = new HttpClientFactoryOptions();
                candidate.Configure(name, probe);
                if (!probe.HttpMessageHandlerBuilderActions.Any(SetsPrimaryHandler)) return false;
                primary = candidate;
                return true;
            });
    }

    // Whether a handler builder action sets the primary handler. An action that adds a delegating handler resolves it from the builder's services,
    // which the probe has none of.
    private static bool SetsPrimaryHandler(Action<HttpMessageHandlerBuilder> action)
    {
        var probe = new ProbeHandlerBuilder();
        try { action(probe); }
        catch (InvalidOperationException) { return false; }
        using (probe.PrimaryHandler) return probe.PrimaryHandler is not ProbeHandlerBuilder.Unset;
    }

    private sealed class ProbeHandlerBuilder : HttpMessageHandlerBuilder
    {
        public sealed class Unset : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        public override string? Name { get; set; }
        public override HttpMessageHandler PrimaryHandler { get; set; } = new Unset();
        public override IList<DelegatingHandler> AdditionalHandlers { get; } = [];
        public override IServiceProvider Services { get; } = new ServiceCollection().BuildServiceProvider();
        public override HttpMessageHandler Build() => throw new NotSupportedException();
    }

    /// <summary>
    /// Replaces the issuer egress client with one that trusts <paramref name="root"/>, which issued the upstream providers' certificates. A
    /// deployment trusts a private issuer root through the process trust store (<c>SSL_CERT_FILE</c> in the image), which in-process hosts cannot set
    /// per host. Only the server certificate validation differs: the client keeps the production egress check, pooling, proxy and redirect settings.
    /// </summary>
    public static void TrustIssuers(this IHostApplicationBuilder builder, X509Certificate2 root) =>
        builder.ReplaceForTest<IssuerHttp>(Owner, ServiceDescriptor.Singleton(provider => new IssuerHttp(new SocketsHttpHandler
        {
            SslOptions = new() { RemoteCertificateValidationCallback = (_, certificate, _, errors) => TestCertificates.Trusts(root, certificate, errors) }
        }, provider.GetRequiredService<IssuerEgress>())));

    /// <summary>Replaces the clock of the process.</summary>
    public static void ReplaceTime(this IHostApplicationBuilder builder, TimeProvider time) =>
        builder.ReplaceForTest<TimeProvider>(Owner, ServiceDescriptor.Singleton<TimeProvider>(time));
}

/// <summary>Profile host configuration values, with the keys the test requested itself rather than taking from the fixture's defaults.</summary>
public sealed class ProfileValues : Dictionary<string, string?>
{
    public ProfileValues(IEnumerable<KeyValuePair<string, string?>> values) : base(values) { }

    /// <summary>The profile files the values name, whose workload certificate of the composed profile a profile host adds.</summary>
    public ProfileFiles? Files { get; init; }

    public HashSet<string> Requested { get; } = new(StringComparer.Ordinal);
}
