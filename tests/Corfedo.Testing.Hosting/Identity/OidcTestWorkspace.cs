using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Data.Execution;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Identity.Composition;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Changes;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Transport;
using Corfedo.Troupe.AspNetCore;
using Corfedo.Troupe.Testing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Testing.Hosting.Identity;

/// <summary>
/// A workspace whose preferred connection signs in through an upstream OIDC provider of its own (HTTPS on loopback with the profile files' server
/// certificate, reached by the platform's own client in the <c>AllowPrivateNetwork</c> issuer egress mode), and two replicas the browser reaches on the workspace host over their
/// browser HTTPS listeners. The replicas are either slices within the <c>issuer</c> profile that complete sign-ins themselves
/// (<see cref="CreateAsync"/>), or <c>web</c> profiles beside an <c>issuer</c> profile process that the browser's ingress routes the issuer paths
/// to (<see cref="CreateWebAsync"/>). Every process reads the same <see cref="ProfileFiles"/>, whose active secret key encrypts the connection's
/// client secret.
/// </summary>
public sealed class OidcTestWorkspace : IAsyncDisposable
{
    /// <summary>The key of the product secrets that the fixture's connection secrets are stored under.</summary>
    public const string SecretKeyId = "workspace";

    /// <summary>Workspace hosts under <see cref="WorkspaceHostRouting.BaseDomain"/>, reached without a proxy.</summary>
    public static readonly HostingOptions Hosting = new()
    {
        Mode = HostingMode.MultiTenant, BaseDomain = WorkspaceHostRouting.BaseDomain, FinderOrigin = new("https://app." + WorkspaceHostRouting.BaseDomain + "/")
    };

    // The issuer egress value of every process that reaches the provider, which serves HTTPS on loopback.
    private static readonly IReadOnlyDictionary<string, string?> Egress = new Dictionary<string, string?>
    {
        ["Identity:IssuerEgress:Mode"] = nameof(IssuerEgressMode.AllowPrivateNetwork)
    };

    public ProfileFiles Files { get; } = new(serverDnsName: "*." + WorkspaceHostRouting.BaseDomain);
    public PostgresDatabase Database { get; private set; } = null!;
    public OidcTestProvider Provider { get; private set; } = null!;
    public HttpsTestServer First { get; private set; } = null!;
    public HttpsTestServer Second { get; private set; } = null!;
    /// <summary>The issuer process of <see cref="CreateWebAsync"/>, which the browser's ingress sends the issuer paths to; null for slices.</summary>
    public HttpsTestServer? Issuer { get; private set; }
    public Guid ConnectionId { get; } = Guid.NewGuid();
    /// <summary>The workspace owning the connection; <c>prepareAsync</c> creates it, otherwise the fixture does.</summary>
    public Guid TenantId { get; private init; }
    public HttpClient Browser { get; private set; } = null!;
    /// <summary>What the slices' issuer Gateway client was asked to invoke, unless the test supplies that client.</summary>
    public ConcurrentQueue<(object Operation, InvocationAuthority Authority)> IssuerInvocations { get; } = new();
    private readonly byte[] _encryptionKey = RandomNumberGenerator.GetBytes(32);
    private readonly List<HttpsTestServer> _servers = [];
    private X509Certificate2 _root = null!;
    private HttpClient _providerClient = null!;

    public CorfedoDbContext SystemDb() => new(ProductDatabaseOptions.Create(Database.ConnectionString), new() { Kind = DatabaseAccessKind.System });

    /// <summary>
    /// The reason a failed sign-in returned the browser with: a non-cacheable 303 to a local path carrying it. Null for any other response.
    /// </summary>
    public static string? FailureReason(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.SeeOther || response.Headers.CacheControl?.NoStore != true
            || response.Headers.Location is not { IsAbsoluteUri: false } location || !location.OriginalString.StartsWith('/')) return null;
        var path = location.OriginalString.Split('#')[0];
        var query = path.IndexOf('?') is var start and >= 0 ? path[(start + 1)..].Split('&') : [];
        return query.Select(x => x.Split('=', 2)).Where(x => x.Length == 2 && x[0] == SignInFailure.Parameter).Select(x => x[1]).SingleOrDefault();
    }

    /// <summary>
    /// Replicas composing <see cref="SignInCompletion"/> with the browser HTTPS listener and the issuer's calls, a slice within the <c>issuer</c>
    /// profile, with the sign-in endpoints <c>/login</c>, <c>/fresh</c> (fresh authentication within a minute) and <c>/me</c> (the browser identity)
    /// and the test's <paramref name="endpoints"/>, all owned by the slice's test root. The issuer's Gateway client is replaced by
    /// <paramref name="issuerGateway"/>, or one that records into <see cref="IssuerInvocations"/>; <paramref name="overrides"/> replaces externals.
    /// </summary>
    public static Task<OidcTestWorkspace> CreateAsync(ActorKind? knownActor = null, Func<OidcTestWorkspace, Task>? prepareAsync = null, Guid? tenantId = null,
        Action<IEndpointRouteBuilder, OidcTestWorkspace>? endpoints = null, Func<IServiceProvider, IGateway>? issuerGateway = null,
        Action<IServiceCollection>? services = null, Action<IHostApplicationBuilder>? overrides = null) =>
        CreateAsync(knownActor, prepareAsync, tenantId, async f =>
        {
            var runtime = await f.Database.CreateRuntimeConnectionAsync();
            var authentication = await f.Database.CreateAuthenticationConnectionAsync();
            f.First = await f.StartAsync(values => f.Slice(values, endpoints, issuerGateway, services, overrides), runtime, authentication);
            f.Second = await f.StartAsync(values => f.Slice(values, endpoints, issuerGateway, services, overrides), runtime, authentication);
        });

    /// <summary>
    /// Replicas composing the <c>web</c> profile and an <c>issuer</c> profile process at the same origin, which completes the sign-ins Web starts.
    /// <paramref name="web"/> and <paramref name="issuer"/> apply each process's test-owned overrides; <paramref name="configuration"/> adds or
    /// changes Web's settings values and <paramref name="map"/> maps Web's test endpoints before the composed ones.
    /// </summary>
    public static Task<OidcTestWorkspace> CreateWebAsync(Action<IHostApplicationBuilder> web, Action<IHostApplicationBuilder> issuer,
        ActorKind? knownActor = null, Func<OidcTestWorkspace, Task>? prepareAsync = null, Guid? tenantId = null,
        IReadOnlyDictionary<string, string?>? configuration = null, Action<WebApplication>? map = null) =>
        CreateAsync(knownActor, prepareAsync, tenantId, async f =>
        {
            var runtime = await f.Database.CreateRuntimeConnectionAsync();
            var authentication = await f.Database.CreateAuthenticationConnectionAsync();
            f.Issuer = await f.StartAsync(values => ProfileHost.Build("issuer", values, builder => { f.TrustProvider(builder); issuer(builder); }),
                await f.Database.CreateConnectionAsync(GrantSet.Runtime, GrantSet.OAuthIssuer), await f.Database.CreateOAuthIssuerConnectionAsync());
            f.First = await f.StartAsync(values => ProfileHost.Build("web", values, builder => { f.TrustProvider(builder); web(builder); }, map),
                runtime, authentication, configuration);
            f.Second = await f.StartAsync(values => ProfileHost.Build("web", values, builder => { f.TrustProvider(builder); web(builder); }, map),
                runtime, authentication, configuration);
        });

    private static async Task<OidcTestWorkspace> CreateAsync(ActorKind? knownActor, Func<OidcTestWorkspace, Task>? prepareAsync, Guid? tenantId,
        Func<OidcTestWorkspace, Task> start)
    {
        var f = new OidcTestWorkspace { TenantId = tenantId ?? Guid.NewGuid() };
        try
        {
            f.Files.ActivateSecretKey(SecretKeyId, f._encryptionKey);
            f._root = X509Certificate2.CreateFromPem(f.Files.RootCertificate);
            f.Provider = await OidcTestProvider.StartAsync(f.Files.ServerCertificateWithKey());
            f.Database = await PostgresDatabase.CreateAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            if (knownActor is { } kind)
            {
                await using var db = f.SystemDb();
                var actor = new Actor { ActorId = Guid.NewGuid(), Kind = kind };
                db.Actors.Add(actor);
                db.ExternalIdentities.Add(new() { ActorId = actor.ActorId, Issuer = f.Provider.Issuer, Subject = "provider-subject", VerifiedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(timeout.Token);
            }
            if (prepareAsync is not null) await prepareAsync(f);
            using (var encryption = f.Encryption())
            {
                await using var db = f.SystemDb();
                if (!await db.Tenants.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).AnyAsync(x => x.TenantId == f.TenantId, timeout.Token))
                {
                    db.Tenants.Add(new() { TenantId = f.TenantId, Name = "Protocol test", Slug = "protocol-test" });
                    db.TenantSlugs.Add(new() { Slug = "protocol-test", TenantId = f.TenantId, CreatedAt = DateTimeOffset.UtcNow });
                    db.TenantAccessStates.Add(new() { TenantId = f.TenantId });
                }
                SignInConnectionSeed.Add(db, new SecretStorage(db, encryption), f.TenantId, f.ConnectionId, f.Provider.Issuer, f.Provider.ClientId,
                    f.Provider.ClientSecret, preferred: true, name: "Protocol test");
                await db.SaveChangesAsync(timeout.Token);
            }
            await start(f);
            f.Browser = f.NewBrowser();
            f._providerClient = new(TestCertificates.TrustedHttpHandler(f._root)) { Timeout = TimeSpan.FromSeconds(15) };
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }

    /// <summary>A browser of its own: cookies per workspace host, the processes' certificate authority trusted and the origin's ingress in front.</summary>
    public HttpClient NewBrowser()
    {
        var transport = TestCertificates.TrustedHttpHandler(_root);
        transport.UseCookies = false;
        return new(new WorkspaceHostRouting { InnerHandler = new Ingress(this) { InnerHandler = transport } }) { Timeout = TimeSpan.FromSeconds(15) };
    }

    /// <summary>
    /// Starts a sign-in at <paramref name="loginPath"/> in <paramref name="browser"/>, or the fixture's browser, as the person
    /// <paramref name="subject"/> chooses on the provider's page, or the provider's <see cref="OidcTestProvider.Subject"/>.
    /// </summary>
    public async Task<OidcCallback> BeginAsync(string loginPath = "/login", HttpClient? browser = null, string? subject = null)
    {
        using var challenge = await (browser ?? Browser).GetAsync(new Uri(First.Address, loginPath));
        if (challenge.StatusCode != HttpStatusCode.Redirect) throw new InvalidOperationException($"Expected OIDC challenge, got {challenge.StatusCode}.");
        await AllowCallbacksAsync();
        var location = challenge.Headers.Location!;
        if (subject is not null) location = new Uri(location.AbsoluteUri + "&subject=" + Uri.EscapeDataString(subject));
        using var authorize = await _providerClient.GetAsync(location);
        if (authorize.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException($"Expected issuer form_post, got {authorize.StatusCode}.");
        var form = XElement.Parse(await authorize.Content.ReadAsStringAsync());
        return new() { Address = new Uri(form.Attribute("action")!.Value),
            Fields = form.Elements("input").ToDictionary(x => x.Attribute("name")!.Value, x => x.Attribute("value")!.Value) };
    }

    /// <summary>
    /// Posts the provider's response to the callback address as the browser does. The origin's ingress serves it with the replica the address names,
    /// or with <paramref name="secondReplica"/> the second replica, as a load balancer may; the issuer paths of <see cref="CreateWebAsync"/> reach the
    /// issuer process either way.
    /// </summary>
    public Task<HttpResponseMessage> CompleteAsync(OidcCallback callback, bool secondReplica = false, HttpClient? browser = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, callback.Address) { Content = new FormUrlEncodedContent(callback.Fields) };
        if (secondReplica) request.Options.Set(Ingress.Replica, Second);
        return (browser ?? Browser).SendAsync(request);
    }

    // The provider redirects only to each replica's callback of each connection that names it, on the host of the connection's workspace.
    private async Task AllowCallbacksAsync()
    {
        await using var db = SystemDb();
        var connections = await db.SignInConnectionRevisions.IgnoreQueryFilters().Where(revision => revision.Issuer == Provider.Issuer)
            .Join(db.Tenants.IgnoreQueryFilters(), revision => revision.TenantId, tenant => tenant.TenantId,
                (revision, tenant) => new { revision.ConnectionId, tenant.Slug })
            .Distinct().ToListAsync();
        foreach (var server in new[] { First, Second })
            foreach (var connection in connections)
                Provider.AddRedirect(new Uri($"https://{connection.Slug}.{WorkspaceHostRouting.BaseDomain}:{server.Address.Port}"
                    + SignInSchemes.CallbackPath(connection.ConnectionId)));
    }

    // Every process that completes sign-ins trusts the provider's certificate.
    private void TrustProvider(IHostApplicationBuilder builder) => builder.TrustIssuers(_root);

    // The profile host values with the browser HTTPS listener on a free port serving the files' certificate, the provider reached over HTTPS on
    // loopback in the AllowPrivateNetwork egress mode, and remote destinations that the tests replace. The browser listener's setting names its
    // port, which a fresh composition replaces when another socket took it first.
    private async Task<HttpsTestServer> StartAsync(Func<IReadOnlyDictionary<string, string?>, WebApplication> build, string corfedo, string authentication,
        IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var server = await ProfileHost.StartOnFreePortAsync(port => StartAsync(build, port, corfedo, authentication, configuration));
        _servers.Add(server);
        return server;
    }

    private async Task<HttpsTestServer> StartAsync(Func<IReadOnlyDictionary<string, string?>, WebApplication> build, int port, string corfedo,
        string authentication, IReadOnlyDictionary<string, string?>? configuration)
    {
        var values = new Dictionary<string, string?>
        {
            ["Browser:Https:Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Browser:Https:Certificate"] = Files.ServerCertificate, ["Browser:Https:Key"] = Files.ServerKey,
            ["Workload:Addresses:gateway"] = "https://gateway.invalid:8443", ["Workload:Addresses:ai-api"] = "https://ai-api.invalid:8443"
        };
        foreach (var (key, value) in Egress) values[key] = value;
        var app = build(ProfileHost.Configuration(Files, Hosting, corfedo, authentication, configuration, values));
        var server = new HttpsTestServer(app, new Uri($"https://localhost:{port}/"));
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await app.StartAsync(startup.Token);
            await FeedClocks.ReadyAsync(app.Services);
        }
        catch { await server.DisposeAsync(); throw; }
        return server;
    }

    private WebApplication Slice(IReadOnlyDictionary<string, string?> values, Action<IEndpointRouteBuilder, OidcTestWorkspace>? endpoints,
        Func<IServiceProvider, IGateway>? issuerGateway, Action<IServiceCollection>? services, Action<IHostApplicationBuilder>? overrides) =>
        ProfileHost.BuildWebSlice("issuer", root =>
        {
            root.Requires<SignInCompletion>().Requires<BrowserHttps>().Requires<IssuerCalls>().Requires<OperationCatalogueComponent>();
            if (services is not null) root.Services(services);
            root.Endpoints(routes =>
            {
                routes.MapGet("/login", () => Results.Challenge(OidcAuthentication.ChallengeProperties("/me", InvocationChannel.Browser),
                    [SignInSchemes.Working(ConnectionId)]));
                routes.MapGet("/fresh", () => Results.Challenge(OidcAuthentication.FreshAuthenticationProperties("/me", InvocationChannel.Browser, 60),
                    [SignInSchemes.Working(ConnectionId)]));
                routes.MapGet("/me", (HttpContext context) => Results.Json(new
                {
                    actor = AuthenticationIdentity.Identifier(context.User, AuthenticationIdentity.ActorClaim),
                    session = AuthenticationIdentity.Identifier(context.User, AuthenticationIdentity.SessionClaim),
                    connection = AuthenticationIdentity.Identifier(context.User, AuthenticationIdentity.ConnectionClaim)
                })).RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = AuthenticationIdentity.BrowserScheme });
                endpoints?.Invoke(routes, this);
            });
        }, values, (builder, _) =>
        {
            TrustProvider(builder);
            // The issuer's Gateway client is the test's, or one that records.
            builder.ReplaceForTest<IGateway>(ProfileHost.Owner, ServiceDescriptor.KeyedSingleton<IGateway>(PlatformRole.Issuer,
                (provider, _) => issuerGateway?.Invoke(provider) ?? new RecordingGateway(IssuerInvocations)), PlatformRole.Issuer);
            overrides?.Invoke(builder);
        });

    /// <summary>Stages another connection of <see cref="TenantId"/> whose secret the fixture's processes can read.</summary>
    public void AddConnection(CorfedoDbContext db, Guid connection, string issuer, string clientId, string clientSecret, bool allowed, string name)
    {
        using var encryption = Encryption();
        SignInConnectionSeed.Add(db, new SecretStorage(db, encryption), TenantId, connection, issuer, clientId, clientSecret, allowed: allowed, name: name);
    }

    /// <summary>
    /// A workspace of its own on the running processes, as setup creates one: a generated slug, an actor known to the provider under a subject of
    /// its own as its administrator, a preferred connection through the provider and a browser of its own. It returns once every process
    /// resolves the workspace's host.
    /// </summary>
    public async Task<OidcWorkspace> AddWorkspaceAsync()
    {
        var tenant = Guid.NewGuid();
        var workspace = new OidcWorkspace(tenant, "w" + tenant.ToString("N")[..12], Guid.NewGuid(), Guid.NewGuid(), "subject-" + tenant.ToString("N"), NewBrowser());
        try
        {
            await using (var db = SystemDb())
            {
                db.Actors.Add(new() { ActorId = workspace.ActorId, Kind = ActorKind.User });
                db.ExternalIdentities.Add(new() { ActorId = workspace.ActorId, Issuer = Provider.Issuer, Subject = workspace.Subject, VerifiedAt = DateTimeOffset.UtcNow });
                db.Tenants.Add(new() { TenantId = tenant, Name = "Team", Slug = workspace.Slug });
                db.TenantSlugs.Add(new() { Slug = workspace.Slug, TenantId = tenant, CreatedAt = DateTimeOffset.UtcNow });
                db.TenantAccessStates.Add(new() { TenantId = tenant });
                db.Memberships.Add(new() { TenantId = tenant, ActorId = workspace.ActorId, Role = MembershipRole.Administrator });
                using (var encryption = Encryption())
                    SignInConnectionSeed.Add(db, new SecretStorage(db, encryption), tenant, workspace.ConnectionId, Provider.Issuer, Provider.ClientId,
                        Provider.ClientSecret, preferred: true, name: "Protocol test");
                ChangeFeed.Record(db, ChangeKind.TenantHost, tenant, null, 1);
                ChangeFeed.Record(db, ChangeKind.TenantAccess, tenant, null, 1);
                await db.SaveChangesAsync();
            }
            foreach (var server in new[] { First, Second })
                Provider.AddRedirect(new Uri($"https://{workspace.Slug}.{WorkspaceHostRouting.BaseDomain}:{server.Address.Port}"
                    + SignInSchemes.CallbackPath(workspace.ConnectionId)));
            // A process serves the host once its mapping has reloaded, which follows the feed's application.
            var host = workspace.Slug + "." + WorkspaceHostRouting.BaseDomain;
            foreach (var server in _servers)
            {
                var hosts = server.Application.Services.GetRequiredService<WorkspaceHosts>();
                await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(hosts.Resolve(host) is { IsWorkspace: true }),
                    $"the workspace host at {server.Address}");
            }
            return workspace;
        }
        catch { workspace.Browser.Dispose(); throw; }
    }

    /// <summary>Stages a client secret of <see cref="TenantId"/> that the fixture's processes can read.</summary>
    public Guid AddSecret(CorfedoDbContext db, string clientSecret)
    {
        using var encryption = Encryption();
        return new SecretStorage(db, encryption).AddSignIn(TenantId, System.Text.Encoding.UTF8.GetBytes(clientSecret));
    }

    private SecretEncryption Encryption() => new(SecretKeyId, new Dictionary<string, byte[]> { [SecretKeyId] = _encryptionKey });

    public async ValueTask DisposeAsync()
    {
        Browser?.Dispose(); _providerClient?.Dispose();
        foreach (var server in Enumerable.Reverse(_servers)) await server.DisposeAsync();
        if (Provider is not null) await Provider.DisposeAsync();
        if (Database is not null) await Database.DisposeAsync();
        _root?.Dispose();
        Files.Dispose();
        CryptographicOperations.ZeroMemory(_encryptionKey);
    }

    // The ingress of the workspace origin: the issuer paths reach the issuer process when the workspace has one, a request the test sends to another
    // replica that replica, and everything else the replica the address names. The request keeps its Host header, so the serving process sees the
    // address the browser used.
    private sealed class Ingress(OidcTestWorkspace workspace) : DelegatingHandler
    {
        public static readonly HttpRequestOptionsKey<HttpsTestServer> Replica = new("replica");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (workspace.Issuer is { } issuer && request.RequestUri!.AbsolutePath.StartsWith(IssuerPaths.Prefix + "/", StringComparison.Ordinal))
                request.RequestUri = new UriBuilder(request.RequestUri) { Port = issuer.Address.Port }.Uri;
            else if (request.Options.TryGetValue(Replica, out var replica))
                request.RequestUri = new UriBuilder(request.RequestUri!) { Port = replica.Address.Port }.Uri;
            return base.SendAsync(request, cancellationToken);
        }
    }

    // Records each invocation instead of reaching a Gateway.
    private sealed class RecordingGateway(ConcurrentQueue<(object, InvocationAuthority)> invocations) : IGateway
    {
        public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
        {
            invocations.Enqueue((operation, authority));
            return ValueTask.FromResult(default(T)!);
        }

        public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The issuer streams no operation.");
    }
}

/// <summary>A workspace <see cref="OidcTestWorkspace.AddWorkspaceAsync"/> added: its administrator signs in as <paramref name="Subject"/>.</summary>
public sealed record OidcWorkspace(Guid TenantId, string Slug, Guid ConnectionId, Guid ActorId, string Subject, HttpClient Browser);

public sealed record OidcCallback
{
    public required Uri Address { get; init; }
    public required IReadOnlyDictionary<string, string> Fields { get; init; }
}
