using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Ai.Execution;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Hosting.Identity;
using Corfedo.Testing.Transport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Troupe.Testing;

namespace Corfedo.Channel.Web.Tests.Ai;

/// <summary>
/// The hosts a class's AI Web API tests share: an <see cref="AiWebFixture"/> host set per Gateway transport, each started when a test first asks
/// for it. Tests of a class run one at a time, and each takes a workspace of its own with <see cref="WorkspaceAsync"/>. A test that starts an AI
/// executor, which leases runs from the whole database, creates dedicated hosts with <see cref="AiWebFixture.CreateAsync"/> instead.
/// </summary>
public sealed class AiWebHosts : IAsyncLifetime
{
    private readonly Dictionary<bool, AiWebFixture> _sets = [];

    /// <summary>A workspace of its own, with a provider connection and a profile, on the host set of the transport.</summary>
    internal async Task<AiWebFixture> WorkspaceAsync(bool remote)
    {
        if (!_sets.TryGetValue(remote, out var hosts)) _sets[remote] = hosts = await AiWebFixture.CreateAsync(remote);
        return await AiWebFixture.InWorkspaceAsync(hosts);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var set in _sets.Values) await set.DisposeAsync();
    }
}

/// <summary>The workspace and sign-in of the AI Web API tests, with AI API hosted by the operation transport.</summary>
internal sealed class AiWebFixture : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HostedOwners Roles = new([PlatformRole.Gateway, PlatformRole.AiApi]);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static readonly AiClientTool OpenEditor = new()
    {
        Name = "open_editor", Description = "Opens a file in the caller's editor.",
        ParametersSchema = """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}"""
    };

    public OidcTestWorkspace Web { get; private set; } = null!;
    private Corfedo.Testing.Hosting.Transport.AccessTransport _transport = null!;
    // A workspace on shared hosts owns only its browser.
    private bool _ownsHosts = true;
    private Guid Tenant { get; init; } = Guid.NewGuid();
    public Guid Profile { get; private set; }
    private string Slug { get; init; } = "team";
    private Guid _connection;
    /// <summary>The workspace's browser.</summary>
    public HttpClient Browser { get; private set; } = null!;
    // The subject its administrator signs in as on shared hosts; null on dedicated ones, where the provider's subject signs in.
    private string? _subject;

    public static async Task<AiWebFixture> CreateAsync(bool remote)
    {
        var f = new AiWebFixture();
        try
        {
            f.Web = await OidcTestWorkspace.CreateWebAsync(
                web: builder => builder.ReplaceGateway(PlatformRole.Web, remote ? f._transport.Remote : f._transport.Local),
                issuer: builder => builder.ReplaceGateway(PlatformRole.Issuer, f._transport.Catalog(remote, InvocationChannel.Issuer)),
                ActorKind.User, tenantId: f.Tenant, prepareAsync: async workspace =>
                {
                    await using var db = workspace.SystemDb();
                    var actor = await db.Actors.SingleAsync();
                    db.Tenants.Add(new() { TenantId = f.Tenant, Name = "Team", Slug = f.Slug });
                    db.TenantSlugs.Add(new() { Slug = f.Slug, TenantId = f.Tenant, CreatedAt = DateTimeOffset.UtcNow });
                    db.TenantAccessStates.Add(new() { TenantId = f.Tenant });
                    db.Memberships.Add(new() { TenantId = f.Tenant, ActorId = actor.ActorId, Role = MembershipRole.Administrator });
                    db.Installations.Add(new() { DefaultTenantId = f.Tenant, SingleTenant = false, SetupCompletedAt = DateTimeOffset.UtcNow });
                    await db.SaveChangesAsync();
                    f.Profile = await SeedProfileAsync(db, f.Tenant, actor.ActorId);
                    f._transport = await Corfedo.Testing.Hosting.Transport.AccessTransport.StartAsync(workspace.Database,
                        Fixtures.TestOperations.Gateway, profile: AccessTestHost.GatewayAndAiApi);
                });
            (f._connection, f.Browser) = (f.Web.ConnectionId, f.Web.Browser);
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }

    // A workspace of its own on the hosts of a dedicated fixture, served by every process once the Gateway has applied it too.
    internal static async Task<AiWebFixture> InWorkspaceAsync(AiWebFixture hosts)
    {
        var workspace = await hosts.Web.AddWorkspaceAsync();
        var f = new AiWebFixture
        {
            Web = hosts.Web, _transport = hosts._transport, _ownsHosts = false, Tenant = workspace.TenantId, Slug = workspace.Slug,
            _connection = workspace.ConnectionId, Browser = workspace.Browser, _subject = workspace.Subject
        };
        try
        {
            await using var db = f.Web.SystemDb();
            f.Profile = await SeedProfileAsync(db, f.Tenant, workspace.ActorId);
            var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
            var gateway = f._transport.Services.GetRequiredService<Corfedo.Runtime.Changes.ChangeFeedClock>();
            await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(gateway.AppliedThrough >= now), "committed feed application at the Gateway");
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }

    // A provider connection and a profile; the key is never used, because no executor runs.
    private static async Task<Guid> SeedProfileAsync(Corfedo.Data.Context.CorfedoDbContext db, Guid tenant, Guid actor)
    {
        using var encryption = new SecretEncryption("ai-web-test", new Dictionary<string, byte[]> { ["ai-web-test"] = RandomNumberGenerator.GetBytes(32) });
        var now = DateTimeOffset.UtcNow;
        var connection = new AiProviderConnection
        {
            ProviderConnectionId = Guid.NewGuid(), TenantId = tenant, Name = "Default", Settings = new AnthropicProviderSettings(),
            CredentialRef = new SecretStorage(db, encryption).AddTenant(tenant,
                AiProviderCredential.SecretPurpose(AiProviderCredentialKind.ApiKey), AiProviderCredential.Serialize(new AiProviderApiKey { Key = "key" })), CreatedAt = now
        };
        var profile = new AgentProfile { ProfileId = Guid.NewGuid(), TenantId = tenant, Name = "Default", Availability = AgentProfileAvailability.AllMembers, CreatedAt = now };
        db.AddRange(connection, profile, new AgentProfileVersion
        {
            TenantId = tenant, ProfileId = profile.ProfileId, Version = 1, ProviderConnectionId = connection.ProviderConnectionId, Model = "claude-haiku-5-5",
            CreatedByActorId = actor, CreatedAt = now,
            Settings = new()
            {
                Tools = [], ModelCallBudget = 10, ToolCallsPerResponse = 4, OutputTokensPerCall = 1024, RunDeadlineSeconds = 900, MaximumDepth = 0,
                MaximumFanOut = 0, ContextThresholdPercent = 50
            }
        });
        await db.SaveChangesAsync();
        return profile.ProfileId;
    }

    // An AI Executor process of its own over the workspace database, for dedicated hosts only; its tool calls go to the transport's Gateway.
    public async Task<IHost> StartExecutorAsync()
    {
        var execution = new AgentExecutionOptions { Lease = TimeSpan.FromSeconds(3), TransactionTimeout = TimeSpan.FromMilliseconds(900) };
        var host = await AccessTestHost.BuildAsync(Web.Database, Fixtures.TestOperations.Gateway, profile: AccessTestHost.AiExecutor, configuration: ProfileHost.Values(execution),
            overrides: builder =>
            {
                builder.ReplaceForTest<IAgentModelClients>(ProfileHost.Owner, ServiceDescriptor.Singleton<IAgentModelClients>(new ClientToolModel()));
                builder.ReplaceGateway(PlatformRole.AiExecutor, new LocalGateway(_transport.Destination, Workloads.Caller(PlatformRole.AiExecutor)!));
            });
        await host.StartAsync(Ct);
        return host;
    }

    // Starts a run for the signed-in actor on its browser session, as the browser's start request would.
    public async Task<Guid> StartRunAsync(BrowserSession session, IReadOnlyList<AiClientTool>? clientTools = null)
    {
        var authority = new InvocationAuthority
        {
            Selection = ResourceSelection.All, ContinuityId = session.SessionId, Permissions = DelegatedPermissions.ActiveAll,
            ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = session.ActorId, TenantId = Tenant,
            Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CredentialReference = session.SessionId }
        };
        var started = await _transport.Local.InvokeAsync(new StartAgentRunRequest
        {
            ClientMessageId = Guid.NewGuid(), Text = "Where?", ProfileId = Profile, ClientTools = clientTools ?? []
        }, authority, Ct);
        return started.RunId!.Value;
    }

    public Corfedo.Data.Context.CorfedoDbContext TenantDb(Guid actor) => new(Corfedo.Data.DesignTime.ProductDatabaseOptions.Create(Web.Database.ConnectionString),
        new() { Kind = Corfedo.Data.Execution.DatabaseAccessKind.Tenant, TenantId = Tenant, ActorId = actor });

    public Uri Address(string path) => Address(Web.First, path);
    private Uri Address(HttpsTestServer server, string path) => new($"https://{Slug}.{WorkspaceHostRouting.BaseDomain}:{server.Address.Port}{path}");

    public async Task LoginAsync()
    {
        using var response = await Web.CompleteAsync(await Web.BeginAsync(Address($"/web-api/login/{_connection}?returnUrl=/").AbsoluteUri, Browser, _subject),
            secondReplica: true, Browser);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    public Task<HttpResponseMessage> Get(string path) => Browser.GetAsync(Address(path), Ct);

    public async Task<BrowserSession> SessionAsync()
    {
        using var response = await Get("/web-api/session");
        return (await response.Content.ReadFromJsonAsync<BrowserSession>(Json, Ct))!;
    }

    public async Task<HttpResponseMessage> Post<T>(string path, T body, string? csrf = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Address(path)) { Content = JsonContent.Create(body, options: Json) };
        if (csrf is not null) request.Headers.Add("X-Corfedo-CSRF", csrf);
        return await Browser.SendAsync(request, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_ownsHosts) { Browser?.Dispose(); return; }
        if (_transport is not null) await _transport.DisposeAsync();
        if (Web is not null) await Web.DisposeAsync();
    }

    // A model that calls the editor tool, then answers.
    private sealed class ClientToolModel : IAgentModelClients, IChatClient
    {
        private int _calls;

        public ValueTask<AgentModel> GetAsync(AgentModelTarget target, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AgentModel(this, new() { ContextWindow = 200_000, MaximumOutputTokens = 128_000 }));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var usage = new UsageContent(new() { InputTokenCount = 100, OutputTokenCount = 10 });
            if (Interlocked.Increment(ref _calls) == 1)
            {
                yield return new(ChatRole.Assistant, [new FunctionCallContent("provider-0", OpenEditor.Name, new Dictionary<string, object?> { ["path"] = "src/a.cs" })]);
                yield return new(ChatRole.Assistant, [usage]) { FinishReason = ChatFinishReason.ToolCalls };
            }
            else
            {
                yield return new(ChatRole.Assistant, "Opened.");
                yield return new(ChatRole.Assistant, [usage]) { FinishReason = ChatFinishReason.Stop };
            }
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

internal sealed record SseMessage(string Event, string? Id, JsonElement Data);

internal sealed class SseReader(Stream stream)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly StreamReader _reader = new(stream, Encoding.UTF8);

    public async Task<SseMessage> NextAsync() => await TryNextAsync() ?? throw new InvalidOperationException("The stream ended.");

    // The payload of the next journal event of this kind, within 30 seconds; heartbeats do not extend it.
    public Task<JsonElement> UntilPayloadAsync(string kind) => UntilAsync(kind).WaitAsync(TimeSpan.FromSeconds(30), Ct);

    private async Task<JsonElement> UntilAsync(string kind)
    {
        while (true)
        {
            var message = await NextAsync();
            if (message.Event == "event" && message.Data.GetProperty("event").GetProperty("payload") is var payload
                && payload.GetProperty("kind").GetString() == kind)
                return payload;
        }
    }

    public async Task<SseMessage?> TryNextAsync()
    {
        string? name = null, id = null;
        List<string> data = [];
        while (await _reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Count > 0) return new(name ?? "message", id, JsonDocument.Parse(string.Join('\n', data)).RootElement);
                continue;
            }
            var colon = line.IndexOf(':');
            var (field, value) = colon < 0 ? (line, "") : (line[..colon], line[(colon + 1)..].TrimStart(' '));
            if (field == "event") name = value;
            else if (field == "id") id = value;
            else if (field == "data") data.Add(value);
        }
        return null;
    }
}
