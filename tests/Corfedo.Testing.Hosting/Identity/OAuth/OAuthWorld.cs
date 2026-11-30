using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;
using System.Security.Cryptography;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.OAuth;
using OpenIddict.EntityFrameworkCore.Models;
using Corfedo.Identity.OAuth;
using Corfedo.Identity.OAuth.Issuer;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Persistence;
using Corfedo.Identity.OAuth.ClientMetadata;
using OpenIddict.Abstractions;
using Corfedo.Identity.ClientConnections;
using Corfedo.Identity.SignIn;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.IdentityModel.Tokens;
using Corfedo.Identity.ApiKeys;
using Corfedo.Troupe.Testing;

namespace Corfedo.Testing.Hosting.Identity.OAuth;

/// <summary>
/// Real PostgreSQL with production migrations, the declared issuer and resource profiles composed in process behind a simulated TLS proxy,
/// an upstream OIDC provider of its own that every workspace connection signs in through, and operator services for registration.
/// </summary>
public sealed class OAuthWorld : IAsyncDisposable
{
    public sealed class InjectedFailure : Exception;
    public const string BaseDomain = "corfedo.test";
    /// <summary>Workspace hosts under <see cref="BaseDomain"/>; the fixture tenants are tenant-a (the default) and tenant-b.</summary>
    public static readonly HostingOptions Hosting = new()
    {
        Mode = HostingMode.MultiTenant, BaseDomain = BaseDomain, FinderOrigin = new("https://app." + BaseDomain + "/"),
        TrustedProxies = [IPAddress.Loopback.ToString(), IPAddress.IPv6Loopback.ToString()]
    };
    public static readonly Uri IssuerUri = Hosting.WorkspaceOrigin("tenant-a");
    public static readonly Uri ApiUri = WorkspaceResources.Api(IssuerUri);
    public static readonly Uri McpUri = WorkspaceResources.Mcp(IssuerUri);
    public static readonly Uri OtherIssuerUri = Hosting.WorkspaceOrigin("tenant-b");
    private readonly List<IAsyncDisposable> _servers = [];
    private ProfileFiles _files = null!;
    private string? _issuerRuntime;
    public IdentityFixture Identity { get; private set; } = null!;
    public PostgresDatabase Database => Identity.Database;
    /// <summary>The installation's system actor.</summary>
    public Guid SystemActor => Identity.SystemActor;
    // Signature providers belong to the fixture: a process-global cache would retain a disposed handle for identical key bytes.
    public RsaSecurityKey SigningKey { get; } = new(TestKeys.CreateRsa()) { KeyId = "issuer-signing", CryptoProviderFactory = new() };
    public SymmetricSecurityKey EncryptionKey { get; } = new(RandomNumberGenerator.GetBytes(32)) { KeyId = "issuer-encryption" };
    public string IssuerConnection { get; private set; } = "";
    public string ValidationConnection { get; private set; } = "";

    /// <summary>The issuer's key material: the fixture's signing and encryption keys and the public verification key.</summary>
    public OAuthOptions Keys() => new()
    {
        SigningKeys = [SigningKey], EncryptionKeys = [EncryptionKey],
        VerificationKeys = [new RsaSecurityKey(SigningKey.Rsa.ExportParameters(false)) { KeyId = SigningKey.KeyId }]
    };

    /// <summary>The default issuer settings, changed by <paramref name="configure"/>.</summary>
    public OAuthTestSettings Settings(Action<OAuthTestSettings>? configure = null)
    {
        var settings = new OAuthTestSettings();
        configure?.Invoke(settings);
        return settings;
    }

    private bool _ownsIdentity;

    public static async Task<OAuthWorld> CreateAsync(IdentityFixture? identity = null)
    {
        var world = new OAuthWorld { Identity = identity ?? await IdentityFixture.CreateAsync(), _ownsIdentity = identity is null };
        try
        {
            world.IssuerConnection = await world.Database.CreateOAuthIssuerConnectionAsync();
            world.ValidationConnection = await world.Database.CreateOAuthValidationConnectionAsync();
            var signing = JsonWebKeyConverter.ConvertFromRSASecurityKey(world.SigningKey);
            signing.Use = "sig";
            var encryption = JsonWebKeyConverter.ConvertFromSymmetricSecurityKey(world.EncryptionKey);
            encryption.Use = "enc";
            // The server certificate also covers the workspace hosts, which browsers name over the issuer's browser HTTPS listener.
            world._files = new(JsonSerializer.Serialize(new { keys = new[] { signing, encryption } }), "*." + BaseDomain);
            // The fixture's sign-in secrets decrypt with its own key; the provider takes their client and secret.
            world._files.AddSecretKey(IdentityFixture.SecretKeyId, world.Identity.SecretKey);
            world._root = X509Certificate2.CreateFromPem(world._files.RootCertificate);
            world.Provider = await world.StartProviderAsync();
            await using var db = world.Identity.SystemDb();
            await db.SignInConnectionRevisions.IgnoreQueryFilters().Where(x => x.Issuer == IdentityFixture.Issuer)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.Issuer, world.Provider.Issuer).SetProperty(r => r.ClientId, world.Provider.ClientId));
            return world;
        }
        catch { await world.DisposeAsync(); throw; }
    }

    /// <summary>The operator commands' client registry and system-scoped product context.</summary>
    public Task<T> OperatorAsync<T>(Func<ClientRegistry, CorfedoDbContext, Task<T>> operation) =>
        OperatorServicesAsync(services => operation(services.GetRequiredService<ClientRegistry>(), services.GetRequiredService<CorfedoDbContext>()));

    public Task<bool> RevokeConnectionAsync(Guid connection) =>
        OperatorServicesAsync(services => services.GetRequiredService<ClientConnectionRevocation>().RevokeAsync(connection, Operator("oauth-connection revoke"),
            ConnectionRevocationCause.Requested, null, default));

    /// <summary>The audit source of an operator command, as the Host commands attribute their changes.</summary>
    public AuditSource Operator(string command) => AuditSource.Operator(SystemActor, command);

    /// <summary>
    /// Runs <paramref name="operation"/> in a scope of a system-scoped context over the test database with what the Identity operator operations use
    /// (<see cref="Corfedo.Identity.Composition.OperatorIdentity"/>), the default API key limits and the fixture's hosting settings.
    /// <paramref name="interceptor"/> intercepts the product context.
    /// </summary>
    public async Task<T> OperatorServicesAsync<T>(Func<IServiceProvider, Task<T>> operation, IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(Database.ConnectionString));
        if (interceptor is not null) options.AddInterceptors(interceptor);
        using var host = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder([]).ConfigureServices(services =>
        {
            services.AddSingleton(TimeProvider.System).AddSingleton(options.Options)
                .AddScoped(_ => new Corfedo.Data.Execution.DatabaseAccessScope { Kind = Corfedo.Data.Execution.DatabaseAccessKind.System })
                .AddScoped<CorfedoDbContext>().AddSingleton<AuditLog>();
            Corfedo.Identity.Composition.OperatorIdentity.Register(services, new ApiKeyLimits(), Hosting);
        }).Build();
        await host.StartAsync();
        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await operation(scope.ServiceProvider);
        }
        finally { await host.StopAsync(); }
    }

    /// <summary>
    /// Runs <paramref name="operation"/>, typically the issuer's <see cref="OAuthMaintenance"/>, as an identity operation in a scope of an issuer
    /// profile host built as <see cref="StartIssuerAsync"/> composes it, with <paramref name="configuration"/>, <paramref name="time"/> and
    /// <paramref name="overrides"/>, and not started, so its own maintenance service does not run.
    /// </summary>
    public async Task<T> IssuerServicesAsync<T>(Func<IServiceProvider, Task<T>> operation, IReadOnlyDictionary<string, string?>? configuration = null,
        TimeProvider? time = null, Action<IHostApplicationBuilder>? overrides = null, bool development = false)
    {
        await using var app = ProfileHost.Build("issuer-gateway", Configuration(await CombinedConnectionAsync(), IssuerConnection, configuration), builder =>
        {
            if (time is not null) builder.ReplaceTime(time);
            overrides?.Invoke(builder);
        }, environment: development ? Environments.Development : null);
        await using var scope = app.Services.CreateAsyncScope();
        // The maintenance service runs each pass as an identity operation.
        IdentityOperationScope.Begin(scope.ServiceProvider);
        return await operation(scope.ServiceProvider);
    }

    /// <summary>Waits for an actual competing database lock in this test's isolated database.</summary>
    public async Task WaitForBlockedTransactionAsync()
    {
        await using var db = Identity.SystemDb();
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () => await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT 1 FROM pg_locks locks JOIN pg_stat_activity activity ON activity.pid = locks.pid
                WHERE activity.datname = current_database() AND NOT locks.granted) AS "Value"
            """).SingleAsync(), "a competing transaction to wait on the database lock");
    }

    /// <summary>The metadata document URL of the default test client.</summary>
    public const string DefaultClientId = "https://clients.corfedo.test/native.json";

    /// <summary>A test client's metadata document URL.</summary>
    public static string ClientId(string name = "native") => $"https://clients.corfedo.test/{name}.json";

    /// <summary>Stores the client row that resolving the client's metadata document creates, without fetching a document.</summary>
    public Task<string> RegisterClientAsync(string name = "native", bool requireDpop = false, string redirect = "http://localhost/callback") =>
        OperatorServicesAsync(async services =>
    {
        var clientId = ClientId(name);
        var document = new ClientMetadataDocument
        {
            ClientId = clientId, ClientName = "Native client", RedirectUris = [redirect], RefreshToken = true, DpopBound = requireDpop
        };
        await services.GetRequiredService<IOpenIddictApplicationManager>().CreateAsync(
            ClientMetadataResolution.Descriptor(new(), document, TimeSpan.FromDays(1), DateTimeOffset.UtcNow));
        return clientId;
    });

    /// <summary>The current origin of a workspace.</summary>
    public async Task<Uri> OriginAsync(Guid tenant)
    {
        await using var db = Identity.SystemDb();
        return Hosting.WorkspaceOrigin(await db.Tenants.IgnoreQueryFilters().Where(x => x.TenantId == tenant).Select(x => x.Slug).SingleAsync());
    }

    /// <summary>Changes a workspace's client policy as the policy operation does: a new revision and a tenant access change-feed row.</summary>
    public async Task SetClientPolicyAsync(Guid tenant, Action<TenantClientPolicy> change)
    {
        await using var db = Identity.SystemDb();
        var policy = await db.ClientPolicies.IgnoreQueryFilters().SingleOrDefaultAsync(x => x.TenantId == tenant);
        if (policy is null) db.ClientPolicies.Add(policy = new() { TenantId = tenant });
        else policy.Revision++;
        change(policy);
        var access = await db.TenantAccessStates.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.TenantId == tenant);
        Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.TenantAccess, tenant, (string?)null, access.Revision);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The issuer profile with the Gateway it completes sign-ins through (<c>issuer-gateway</c>): the issuer's own connection for authentication,
    /// a runtime connection with the OAuth lifecycle grants for the product database, and the upstream providers reached over HTTPS on loopback
    /// in the <c>AllowPrivateNetwork</c> issuer egress mode. <paramref name="configuration"/> adds or changes settings values; <paramref name="overrides"/>
    /// records test-owned services and replacements.
    /// </summary>
    public async Task<IssuerServer> StartIssuerAsync(IOAuthPipelineObserver? observer = null, IReadOnlyDictionary<string, string?>? configuration = null,
        TimeProvider? time = null, Action<IHostApplicationBuilder>? overrides = null, bool development = false)
    {
        var connection = await CombinedConnectionAsync();
        // The browser HTTPS listener's setting names its port, which a fresh composition replaces when another socket took it first.
        var (app, browser) = await ProfileHost.StartOnFreePortAsync(async port =>
        {
            var browserListener = new Dictionary<string, string?>
            {
                ["Browser:Https:Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Browser:Https:Certificate"] = _files.ServerCertificate, ["Browser:Https:Key"] = _files.ServerKey
            };
            var started = await ProfileHost.StartAsync("issuer-gateway", Configuration(connection, IssuerConnection, configuration, browserListener), builder =>
            {
                builder.TrustIssuers(_root);
                if (observer is not null) builder.TestServices(ProfileHost.Owner, services => services.AddSingleton(observer));
                if (time is not null) builder.ReplaceTime(time);
                overrides?.Invoke(builder);
            }, environment: development ? Environments.Development : null);
            return (started, new UriBuilder(Uri.UriSchemeHttps, "localhost", port).Uri);
        });
        await ReadyAsync(app);
        var server = new IssuerServer(app, this, browser, _root);
        _servers.Add(server);
        return server;
    }

    /// <summary>
    /// A resource server: the <c>api</c> or <c>mcp</c> profile for <paramref name="resource"/>, or with <paramref name="combined"/> the
    /// <c>identity-and-resources</c> profile, which validates tokens of both channels. API and MCP processes read the product database through
    /// the validation connection, a combined process through a runtime connection with the OAuth lifecycle grants; <paramref name="connection"/>
    /// replaces either. <paramref name="map"/> maps the test's endpoints before the composed ones.
    /// </summary>
    public async Task<ApiServer> StartApiAsync(Uri? resource = null, IReadOnlyDictionary<string, string?>? configuration = null, string? connection = null,
        Action<WebApplication>? map = null, bool combined = false, Action<IHostApplicationBuilder>? overrides = null)
    {
        var mcp = resource?.AbsolutePath == "/" + WorkspaceResources.McpPath;
        var profile = combined ? "identity-and-resources" : mcp ? "mcp" : "api";
        var values = Configuration(connection ?? (combined ? await CombinedConnectionAsync() : ValidationConnection), combined ? IssuerConnection : null,
            configuration);
        var app = await ProfileHost.StartAsync(profile, values, builder =>
        {
            builder.TestServices(ProfileHost.Owner, services => services.AddHttpContextAccessor()
                .AddSingleton<RecordingSubscriber>().AddSingleton<IChangeFeedSubscriber>(provider => provider.GetRequiredService<RecordingSubscriber>()));
            // The combined process completes sign-ins as the issuer does.
            if (combined) builder.TrustIssuers(_root);
            overrides?.Invoke(builder);
        }, map);
        await ReadyAsync(app);
        var server = new ApiServer(app, this);
        _servers.Add(server);
        return server;
    }

    // The profile host values with the upstream providers on loopback and the fixture's other defaults, the test's on top.
    private ProfileValues Configuration(string corfedo, string? authentication, IReadOnlyDictionary<string, string?>? configuration,
        IReadOnlyDictionary<string, string?>? defaults = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Identity:IssuerEgress:Mode"] = nameof(IssuerEgressMode.AllowPrivateNetwork),
            ["Workload:Addresses:gateway"] = "https://gateway.invalid:8443", ["Workload:Addresses:ai-api"] = "https://ai-api.invalid:8443"
        };
        foreach (var (key, value) in defaults ?? new Dictionary<string, string?>()) values[key] = value;
        return ProfileHost.Configuration(_files, Hosting, corfedo, authentication, configuration, values);
    }

    /// <summary>
    /// Client metadata resolution enabled for documents that a loopback test server serves, a development-only setting: the issuer runs in the
    /// Development environment.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string?> ClientMetadataDocuments = new Dictionary<string, string?>
    {
        ["Identity:OAuth:ClientMetadata:Enabled"] = "true", ["Identity:OAuth:ClientMetadata:AllowPrivateNetwork"] = "true"
    };

    /// <summary>
    /// Trusts <paramref name="root"/> for client metadata documents, a development-only setting; certificates have no configuration value.
    /// </summary>
    public static void TrustDocuments(IHostApplicationBuilder builder, X509Certificate2 root) =>
        builder.TestServices(ProfileHost.Owner, services => services.PostConfigure<ClientMetadataOptions>(options => options.TrustedRoots = [root]));

    /// <summary>The upstream provider every workspace connection of the fixture signs in through.</summary>
    public OidcTestProvider Provider { get; private set; } = null!;

    private readonly List<OidcTestProvider> _providers = [];
    private X509Certificate2 _root = null!;

    /// <summary>
    /// Starts an upstream provider over HTTPS with the fixture files' server certificate, which takes the seeded connections' client secret and
    /// redirects to the issuer's callbacks of the connections that name it. The fixture disposes it.
    /// </summary>
    public async Task<OidcTestProvider> StartProviderAsync()
    {
        var provider = await OidcTestProvider.StartAsync(_files.ServerCertificateWithKey());
        _providers.Add(provider);
        provider.ClientSecret = SignInConnectionSeed.DefaultSecret;
        return provider;
    }

    // The providers redirect only to the issuer's callback of each connection that names them, on the origin of the connection's workspace.
    internal async Task AllowCallbacksAsync()
    {
        await using var db = Identity.SystemDb();
        var connections = await db.SignInConnectionRevisions.IgnoreQueryFilters()
            .Join(db.Tenants.IgnoreQueryFilters(), revision => revision.TenantId, tenant => tenant.TenantId,
                (revision, tenant) => new { revision.Issuer, revision.ConnectionId, tenant.Slug })
            .Distinct().ToListAsync();
        foreach (var provider in _providers)
            foreach (var connection in connections.Where(connection => connection.Issuer == provider.Issuer))
                provider.AddRedirect(new Uri(Hosting.WorkspaceOrigin(connection.Slug), SignInSchemes.CallbackPath(connection.ConnectionId)));
    }

    /// <summary>The external identity an actor signs in with at <see cref="Provider"/>, created on first use.</summary>
    internal async Task<string> SubjectAsync(Guid actor)
    {
        var subject = actor.ToString("N");
        await using var db = Identity.SystemDb();
        if (!await db.ExternalIdentities.IgnoreQueryFilters().AnyAsync(x => x.Issuer == Provider.Issuer && x.Subject == subject))
        {
            db.ExternalIdentities.Add(new() { Issuer = Provider.Issuer, Subject = subject, ActorId = actor, VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        return subject;
    }

    /// <summary>Stages an allowed connection of <paramref name="tenant"/> on <see cref="Provider"/>.</summary>
    public Guid AddConnection(CorfedoDbContext db, Guid tenant) => Identity.AddConnection(db, tenant, Provider.Issuer, Provider.ClientId);

    /// <summary>The product connection of a combined resource process: a runtime login with the OAuth lifecycle grants.</summary>
    public async Task<string> CombinedConnectionAsync() => _issuerRuntime ??= await Database.CreateConnectionAsync(GrantSet.Runtime, GrantSet.OAuthIssuer);

    // The sign-in client exists only for one sign-in: it is registered before it and removed with its abandoned request afterwards, so the tests'
    // clients, requests and maintenance see no fixture rows.
    private readonly SemaphoreSlim _signInClient = new(1, 1);

    internal async Task<IAsyncDisposable> SignInClientAsync()
    {
        await _signInClient.WaitAsync();
        try { await RegisterClientAsync("sign-in"); }
        catch { _signInClient.Release(); throw; }
        return new SignInClient(this);
    }

    private sealed class SignInClient(OAuthWorld world) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var db = world.Identity.SystemDb();
                var application = db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().Where(x => x.ClientId == ClientId("sign-in"));
                await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().Where(x => application.Any(a => a.Id == x.Application!.Id)).ExecuteDeleteAsync();
                await application.ExecuteDeleteAsync();
            }
            finally { world._signInClient.Release(); }
        }
    }

    // Like a deployed public role, a server is ready once its change feed is current, which includes the workspace hosts.
    private static async Task ReadyAsync(WebApplication app)
    {
        var clock = app.Services.GetRequiredService<ChangeFeedClock>();
        using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!clock.IsFresh) await Task.Delay(10, ready.Token);
    }

    /// <summary>A client of the upstream providers, which trusts their certificates.</summary>
    internal HttpClient ProviderClient() => new(TestCertificates.TrustedHttpHandler(_root));

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers) await server.DisposeAsync();
        ((IDisposable)SigningKey.CryptoProviderFactory.CryptoProviderCache).Dispose();
        SigningKey.Rsa.Dispose();
        foreach (var provider in _providers) await provider.DisposeAsync();
        _root?.Dispose();
        if (_ownsIdentity && Identity is not null) await Identity.DisposeAsync();
        _files?.Dispose();
        _signInClient.Dispose();
    }
}

public class TestServer(WebApplication app, Uri? browser = null, X509Certificate2? root = null) : IAsyncDisposable
{
    public WebApplication App { get; } = app;
    /// <summary>The public listener's address.</summary>
    public Uri Address { get; } = app.ListenerAddress(Uri.UriSchemeHttp, "127.0.0.1");
    /// <summary>The browser HTTPS listener's address, for a server that serves one.</summary>
    public Uri? BrowserAddress { get; } = browser;
    public IServiceProvider Services => App.Services;
    private bool _disposed;

    /// <summary>Stops and disposes the server; a test that stopped it for a restart leaves the second call nothing to do.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await App.StopAsync(timeout.Token); }
        finally { await App.DisposeAsync(); }
    }

    /// <summary>Waits until this server resolves a workspace host created or renamed after it started.</summary>
    public Task WaitForHostAsync(string host) => Corfedo.Testing.Processes.Eventual.UntilAsync(
        () => Task.FromResult(Services.GetRequiredService<WorkspaceHosts>().Resolve(host) is not null), $"the server to resolve {host}");

    /// <summary>
    /// A client of a workspace host (tenant-a by default); cookies are kept per client. Over HTTPS it reaches the browser HTTPS listener, trusting
    /// the server certificate, which covers the workspace hosts; on a server without that listener, or with <paramref name="proxied"/> for a host
    /// the certificate does not cover, it reaches the public listener as the trusted proxy that asserts HTTPS. Otherwise it sends plain HTTP to the
    /// public listener.
    /// </summary>
    public HttpClient Client(bool https = true, CookieContainer? cookies = null, DelegatingHandler? handler = null, string? host = null, bool proxied = false)
    {
        var direct = https && !proxied && BrowserAddress is not null;
        var transport = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = true, CookieContainer = cookies ?? new() };
        if (direct) transport.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => TestCertificates.Trusts(root!, certificate, errors);
        if (handler is not null) handler.InnerHandler = transport;
        var client = new HttpClient((HttpMessageHandler?)handler ?? transport) { BaseAddress = direct ? BrowserAddress : Address };
        if (https && !direct) client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.Host = host ?? OAuthWorld.IssuerUri.Host;
        return client;
    }
}

public sealed class IssuerServer(WebApplication app, OAuthWorld world, Uri browser, X509Certificate2 root) : TestServer(app, browser, root)
{
    /// <summary>
    /// Signs the browser <paramref name="client"/> in on its workspace host, as a person does: an authorization request of a sign-in client that
    /// exists only for it starts the workspace's preferred connection, and <see cref="CompleteSignInAsync"/> completes it. Returns the session the
    /// sign-in created.
    /// </summary>
    public async Task<Guid> SignInAsync(HttpClient client, Guid? actor = null, DateTimeOffset? authenticatedAt = null, string? acr = null)
    {
        var person = actor ?? world.Identity.Actor;
        var started = DateTimeOffset.UtcNow.AddSeconds(-1);
        var host = client.DefaultRequestHeaders.Host ?? OAuthWorld.IssuerUri.Host;
        await using (await world.SignInClientAsync())
        {
            var start = await OAuthClient.BeginAsync(client, OAuthWorld.ClientId("sign-in"), WorkspaceResources.Api(new Uri("https://" + host + "/")).AbsoluteUri);
            await CompleteSignInAsync(client, start.Page, person, authenticatedAt, acr);
        }
        await using var db = world.Identity.SystemDb();
        return await db.AuthenticationSessions.IgnoreQueryFilters().Where(x => x.ActorId == person && x.CreatedAt >= started)
            .OrderByDescending(x => x.CreatedAt).Select(x => x.SessionId).FirstAsync();
    }

    /// <summary>
    /// Follows the issuer's redirect to the upstream provider, where <paramref name="actor"/> (the fixture's actor by default) authenticates with
    /// the given evidence, by default a minute before, and posts the provider's response to the issuer's callback as the browser does. The issuer completes the sign-in,
    /// admits the session through the Gateway and sets the browser cookie. Returns the address the callback returns the browser to.
    /// </summary>
    public async Task<string> CompleteSignInAsync(HttpClient client, HttpResponseMessage challenge, Guid? actor = null, DateTimeOffset? authenticatedAt = null,
        string? acr = null)
    {
        using var callback = await CallbackAsync(client, challenge, actor, authenticatedAt, acr);
        if (callback.StatusCode != HttpStatusCode.Redirect || OidcTestWorkspace.FailureReason(callback) is not null)
            throw new InvalidOperationException($"The sign-in did not complete: {(int)callback.StatusCode} {OidcTestWorkspace.FailureReason(callback)}.");
        return callback.Headers.Location!.OriginalString;
    }

    /// <summary>
    /// The issuer's response to the provider's callback for <paramref name="challenge"/>, whether the sign-in completed or failed. Without
    /// <paramref name="statesAuthTime"/> the provider's ID token states no authentication time.
    /// </summary>
    public async Task<HttpResponseMessage> CallbackAsync(HttpClient client, HttpResponseMessage challenge, Guid? actor = null, DateTimeOffset? authenticatedAt = null,
        string? acr = null, bool statesAuthTime = true)
    {
        if (challenge.StatusCode != HttpStatusCode.Redirect || challenge.Headers.Location is not { IsAbsoluteUri: true } upstream)
            throw new InvalidOperationException($"Expected an upstream sign-in, got {(int)challenge.StatusCode}: {await challenge.Content.ReadAsStringAsync()}");
        var evidence = new Dictionary<string, string?> { ["subject"] = await world.SubjectAsync(actor ?? world.Identity.Actor) };
        if (statesAuthTime)
            evidence["auth_time"] = (authenticatedAt ?? DateTimeOffset.UtcNow.AddMinutes(-1)).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (acr is not null) evidence["acr"] = acr;
        await world.AllowCallbacksAsync();
        using var provider = world.ProviderClient();
        using var authorize = await provider.GetAsync(QueryHelpers.AddQueryString(upstream.AbsoluteUri, evidence));
        if (authorize.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException($"The provider refused the sign-in: {(int)authorize.StatusCode}.");
        var form = XElement.Parse(await authorize.Content.ReadAsStringAsync());
        return await client.PostAsync(new Uri(form.Attribute("action")!.Value).PathAndQuery,
            new FormUrlEncodedContent(form.Elements("input").ToDictionary(x => x.Attribute("name")!.Value, x => x.Attribute("value")!.Value)));
    }
}

public sealed class ApiServer(WebApplication app, OAuthWorld world) : TestServer(app)
{
    /// <summary>Waits until this server's change feed has applied every change committed before the call.</summary>
    public async Task WaitForFeedAsync()
    {
        await using var db = world.Identity.SystemDb();
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
        var clock = Services.GetRequiredService<Corfedo.Runtime.Changes.ChangeFeedClock>();
        await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(clock.AppliedThrough >= now), "committed feed application at the resource server");
    }
}

/// <summary>The default values of the issuer's settings: OAuth lifetimes and limits, maintenance, client metadata and API key limits.</summary>
public sealed class OAuthTestSettings
{
    public OAuthSettings OAuth { get; set; } = new();
    public OAuthMaintenanceOptions Maintenance { get; set; } = new();
    public ClientMetadataOptions ClientMetadata { get; set; } = new();
    public ApiKeyLimits ApiKeys { get; set; } = new();
}

/// <summary>Shifts the clock forward for lifecycle deadlines; PostgreSQL keeps its own clock.</summary>
public sealed class OffsetTime(TimeSpan offset) : TimeProvider
{
    public TimeSpan Offset { get; set; } = offset;
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}
