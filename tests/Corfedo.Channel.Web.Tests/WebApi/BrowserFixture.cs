using Corfedo.Testing.Hosting.Identity;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Transport;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Contracts.Access;

namespace Corfedo.Channel.Web.Tests.WebApi;

/// <summary>
/// The hosts a class's tests share: a <see cref="BrowserFixture"/> host set per Gateway transport, each started when a test first asks for it.
/// Tests of a class run one at a time, and each takes a workspace of its own with <see cref="WorkspaceAsync"/>. A test that needs pristine
/// installation state, host settings, a stopped component, an exact record of every operation the hosts ever dispatched, or an AI executor
/// (which leases runs from the whole database) creates dedicated hosts with <see cref="BrowserFixture.CreateAsync"/> instead.
/// </summary>
public sealed class BrowserHosts : IAsyncLifetime
{
    private readonly Dictionary<bool, BrowserFixture> _sets = [];
    private object? _test;

    /// <summary>
    /// A workspace of its own on the host set of the transport. The host sets' operation captures start empty for each test, so
    /// <see cref="BrowserFixture.Operations"/> holds what the current test dispatched.
    /// </summary>
    internal async Task<BrowserFixture> WorkspaceAsync(bool remote)
    {
        if (!_sets.TryGetValue(remote, out var hosts)) _sets[remote] = hosts = await BrowserFixture.CreateAsync(remote);
        if (!ReferenceEquals(_test, TestContext.Current.Test))
        {
            _test = TestContext.Current.Test;
            foreach (var set in _sets.Values) set.Operations.Requests.Clear();
        }
        return await BrowserFixture.InWorkspaceAsync(hosts);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var set in _sets.Values) await set.DisposeAsync();
    }
}

internal sealed class BrowserFixture : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };


    public OidcTestWorkspace Web { get; private set; } = null!;
    private AccessTransport _transport = null!;
    // A workspace on shared hosts owns only its browser.
    private bool _ownsHosts = true;
    public Guid Tenant { get; private init; } = Guid.NewGuid();
    /// <summary>
    /// What the Gateway was asked to dispatch: on dedicated hosts since they started, on shared hosts since the current test took its first
    /// workspace.
    /// </summary>
    public OperationCapture Operations => _transport.Services.GetRequiredService<OperationCapture>();
    /// <summary>The Web API root on the workspace host; routes name no tenant.</summary>
    public string TenantPath => "/web-api";
    public string WorkspacePath => "/web-api/workspace";
    /// <summary>The slug of the workspace of dedicated hosts.</summary>
    public const string InstallationSlug = "team";
    /// <summary>The workspace's slug: <see cref="InstallationSlug"/> on dedicated hosts, generated on shared ones.</summary>
    public string Slug { get; private init; } = InstallationSlug;
    /// <summary>The workspace's preferred sign-in connection.</summary>
    public Guid ConnectionId { get; private set; }
    /// <summary>The workspace's browser.</summary>
    public HttpClient Browser { get; private set; } = null!;
    /// <summary>The subject its administrator signs in as on shared hosts; null on dedicated ones, where the provider's subject signs in.</summary>
    public string? Subject { get; private init; }
    /// <summary>
    /// Two Web replicas and the issuer process at their origin, whose Gateway clients reach the transport's Gateway in process or over its
    /// internal listener. With <paramref name="setupSecretFile"/>, setup of the installation is not complete: its workspace exists and setup reads
    /// the secret from that file; the installation has its system actor. <paramref name="configuration"/> adds or changes Web's settings values and
    /// <paramref name="map"/> maps Web's test endpoints.
    /// </summary>
    public static async Task<BrowserFixture> CreateAsync(bool remote, ChangeFeedOptions? feed = null, string? setupSecretFile = null,
        BundledAccountService? bundled = null, IReadOnlyDictionary<string, string?>? configuration = null, Action<WebApplication>? map = null)
    {
        var f = new BrowserFixture();
        try
        {
            var values = new Dictionary<string, string?>(feed is null ? [] : ProfileHost.Values(feed));
            if (setupSecretFile is not null) values["Access:Setup:SecretFile"] = setupSecretFile;
            if (bundled is not null)
            {
                values["Access:Setup:BundledProvider:Issuer"] = bundled.Issuer.OriginalString;
                values["Access:Setup:BundledProvider:ClientId"] = bundled.ClientId;
                values["Access:Setup:BundledProvider:ClientSecretFile"] = bundled.ClientSecretFile;
            }
            foreach (var (key, value) in configuration ?? new Dictionary<string, string?>()) values[key] = value;
            f.Web = await OidcTestWorkspace.CreateWebAsync(
                web: builder => builder.ReplaceGateway(PlatformRole.Web, remote ? f._transport.Remote : f._transport.Local),
                issuer: builder => builder.ReplaceGateway(PlatformRole.Issuer, f._transport.Catalog(remote, InvocationChannel.Issuer)),
                ActorKind.User, tenantId: f.Tenant, configuration: values, map: map, prepareAsync: async workspace =>
                {
                    // The workspace exists before the servers start, so their host snapshots serve it.
                    await using var db = workspace.SystemDb();
                    var actor = await db.Actors.SingleAsync();
                    db.Tenants.Add(new() { TenantId = f.Tenant, Name = "Team", Slug = f.Slug });
                    db.TenantSlugs.Add(new() { Slug = f.Slug, TenantId = f.Tenant, CreatedAt = DateTimeOffset.UtcNow });
                    db.TenantAccessStates.Add(new() { TenantId = f.Tenant });
                    db.Memberships.Add(new() { TenantId = f.Tenant, ActorId = actor.ActorId, Role = MembershipRole.Administrator });
                    db.Installations.Add(new() { DefaultTenantId = f.Tenant, SingleTenant = false, SetupCompletedAt = setupSecretFile is null ? DateTimeOffset.UtcNow : null });
                    if (setupSecretFile is not null) db.Actors.Add(new() { ActorId = Guid.NewGuid(), Kind = ActorKind.System });
                    await db.SaveChangesAsync();
                    // The Gateway validates connections of the provider, whose HTTPS issuer on loopback its AllowPrivateNetwork egress mode allows.
                    f._transport = await AccessTransport.StartAsync(workspace.Database, TestOperations.Register);
                });
            (f.ConnectionId, f.Browser) = (f.Web.ConnectionId, f.Web.Browser);
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }

    // A workspace of its own on the hosts of a dedicated fixture, served by every process once the Gateway has applied it too.
    internal static async Task<BrowserFixture> InWorkspaceAsync(BrowserFixture hosts)
    {
        var workspace = await hosts.Web.AddWorkspaceAsync();
        var f = new BrowserFixture
        {
            Web = hosts.Web, _transport = hosts._transport, _ownsHosts = false, Tenant = workspace.TenantId, Slug = workspace.Slug,
            ConnectionId = workspace.ConnectionId, Browser = workspace.Browser, Subject = workspace.Subject
        };
        try
        {
            await using var db = f.Web.SystemDb();
            var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
            var gateway = f._transport.Services.GetRequiredService<ChangeFeedClock>();
            await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(gateway.AppliedThrough >= now), "committed feed application at the Gateway");
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }

    /// <summary>A URL on the workspace host of a replica, by default this fixture's workspace; the finder host is <c>app</c>.</summary>
    public Uri Address(HttpsTestServer server, string path, string? slug = null) =>
        new($"https://{slug ?? Slug}.{WorkspaceHostRouting.BaseDomain}:{server.Address.Port}{path}");
    /// <summary>Signs in to the workspace as <paramref name="subject"/>, or its administrator.</summary>
    public async Task LoginAsync(string? subject = null)
    {
        using var response = await Web.CompleteAsync(await Web.BeginAsync(Address(Web.First, $"/web-api/login/{ConnectionId}?returnUrl=/").AbsoluteUri,
            Browser, subject ?? Subject), secondReplica: true, Browser);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.ToString());
    }
    public Task<HttpResponseMessage> Get(string path, string? slug = null) => Browser.GetAsync(Address(Web.First, path, slug));
    public async Task<BrowserSession> SessionAsync()
    {
        using var response = await Get("/web-api/session");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<BrowserSession>())!;
    }
    public Task<HttpResponseMessage> Post<T>(string path, T body, string? csrf = null, bool second = false, string? slug = null) =>
        Send(HttpMethod.Post, path, body, csrf, second, slug);
    public Task<HttpResponseMessage> Put<T>(string path, T body, string? csrf = null, bool second = false) => Send(HttpMethod.Put, path, body, csrf, second, Slug);
    private Task<HttpResponseMessage> Send<T>(HttpMethod method, string path, T body, string? csrf, bool second, string? slug)
    {
        var request = new HttpRequestMessage(method, Address(second ? Web.Second : Web.First, path, slug)) { Content = JsonContent.Create(body, options: Json) };
        if (csrf is not null) request.Headers.Add("X-Corfedo-CSRF", csrf);
        return Send(request);
    }
    private async Task<HttpResponseMessage> Send(HttpRequestMessage request)
    {
        using (request) return await Browser.SendAsync(request);
    }
    public async ValueTask DisposeAsync()
    {
        if (!_ownsHosts) { Browser?.Dispose(); return; }
        if (_transport is not null) await _transport.DisposeAsync();
        if (Web is not null) await Web.DisposeAsync();
    }
}
