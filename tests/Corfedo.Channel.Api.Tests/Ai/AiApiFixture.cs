using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Ai.Execution;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Troupe.Testing;

namespace Corfedo.Channel.Api.Tests.Ai;

/// <summary>
/// The public AI API of one workspace: an API server admitting OAuth credentials, the Gateway and AI API behind the operation transport in
/// process or over gRPC, a profile, and on request an executor process whose model answers by a script.
/// </summary>
internal sealed class AiApiFixture : IAsyncDisposable
{
    public const string AiScopes = "corfedo:ai:invoke corfedo:repositories:code:read offline_access";
    private static readonly HostedOwners Roles = new([PlatformRole.Gateway, PlatformRole.AiApi]);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public OAuthWorld World { get; private set; } = null!;
    public IssuerServer Issuer { get; private set; } = null!;
    public ApiServer Api { get; private set; } = null!;
    public Guid Profile { get; private set; }
    private AccessTransport _transport = null!;
    private readonly List<IHost> _executors = [];

    /// <summary>The fixture, with <paramref name="configuration"/> for the API process, such as its invocation lifetimes.</summary>
    public static async Task<AiApiFixture> CreateAsync(bool remote, IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var f = new AiApiFixture();
        try
        {
            f.World = await OAuthWorld.CreateAsync();
            await f.World.RegisterClientAsync();
            f.Issuer = await f.World.StartIssuerAsync();
            await using (var db = f.World.Identity.SystemDb())
            {
                f.Profile = await SeedProfileAsync(db, f.World.Identity.Tenant, f.World.Identity.Actor);
                // Corfedo AI answers over the API with the profile.
                db.AiTenantSettings.Add(new() { TenantId = f.World.Identity.Tenant, ApiAgentEnabled = true, ApiAgentProfileId = f.Profile, Revision = 1 });
                await db.SaveChangesAsync(Ct);
            }
            f._transport = await AccessTransport.StartAsync(f.World.Identity, TestOperations.Gateway,
                channel: InvocationChannel.Api, profile: AccessTestHost.GatewayAndAiApi);
            f.Api = await f.World.StartApiAsync(configuration: configuration,
                overrides: builder => builder.ReplaceGateway(PlatformRole.Api, remote ? f._transport.RemoteCatalog : f._transport.LocalCatalog));
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }

    /// <summary>A signed-in client connection of the workspace's actor with the given scopes.</summary>
    public Task<IssuedConnection> AuthorizeAsync(string scope = AiScopes) => Flows.AuthorizeAsync(World, Issuer, World.Identity.Tenant, scope: scope);

    public HttpClient Client(IssuedConnection connection)
    {
        var client = Api.Client(host: OAuthClient.Host(connection.AccessToken));
        client.DefaultRequestHeaders.Authorization = new("Bearer", connection.AccessToken);
        return client;
    }

    // A provider connection and a profile; the key is never used, because the executor's model is the script.
    private static async Task<Guid> SeedProfileAsync(Corfedo.Data.Context.CorfedoDbContext db, Guid tenant, Guid actor)
    {
        using var encryption = new SecretEncryption("ai-api-test", new Dictionary<string, byte[]> { ["ai-api-test"] = RandomNumberGenerator.GetBytes(32) });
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

    /// <summary>Turns Corfedo AI over the API on or off, keeping its profile.</summary>
    public async Task SetApiAgentAsync(bool enabled)
    {
        await using var db = TenantDb();
        await db.AiTenantSettings.ExecuteUpdateAsync(x => x.SetProperty(s => s.ApiAgentEnabled, enabled).SetProperty(s => s.Revision, s => s.Revision + 1), Ct);
    }

    /// <summary>An AI Executor process of its own over the workspace database, answering with <see cref="ScriptedModel"/>.</summary>
    public async Task StartExecutorAsync()
    {
        var execution = new AgentExecutionOptions { Lease = TimeSpan.FromSeconds(3), TransactionTimeout = TimeSpan.FromMilliseconds(900) };
        var host = await AccessTestHost.BuildAsync(World.Database, TestOperations.Gateway, profile: AccessTestHost.AiExecutor, configuration: ProfileHost.Values(execution),
            overrides: builder =>
            {
                builder.ReplaceForTest<IAgentModelClients>(ProfileHost.Owner, ServiceDescriptor.Singleton<IAgentModelClients>(new ScriptedModel()));
                builder.ReplaceGateway(PlatformRole.AiExecutor, new LocalGateway(_transport.Destination, Workloads.Caller(PlatformRole.AiExecutor)!));
            });
        await host.StartAsync(Ct);
        _executors.Add(host);
    }

    public Corfedo.Data.Context.CorfedoDbContext TenantDb() => new(Corfedo.Data.DesignTime.ProductDatabaseOptions.Create(World.Database.ConnectionString),
        new() { Kind = Corfedo.Data.Execution.DatabaseAccessKind.Tenant, TenantId = World.Identity.Tenant, ActorId = World.Identity.Actor });

    public static readonly object OpenEditor = new
    {
        name = "open_editor", description = "Opens a file in the caller's editor.",
        parameters = new { type = "object", properties = new { path = new { type = "string" } }, required = new[] { "path" }, additionalProperties = false }
    };

    public static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/" + path) { Content = JsonContent.Create(body, options: ApiJson.Options) };
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
    }

    public static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? lastEventId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/" + path);
        if (lastEventId is not null) request.Headers.Add("Last-Event-ID", lastEventId);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
    }

    /// <summary>Every event of a response until the stream ends.</summary>
    public static async Task<List<SseEvent>> EventsAsync(HttpResponseMessage response)
    {
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var reader = new SseReader(await response.Content.ReadAsStreamAsync(Ct));
        List<SseEvent> events = [];
        while (await reader.TryNextAsync() is { } item) events.Add(item);
        return events;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var executor in _executors) { await executor.StopAsync(); executor.Dispose(); }
        if (_transport is not null) await _transport.DisposeAsync();
        if (World is not null) await World.DisposeAsync();
    }

    /// <summary>
    /// Answers by the conversation's last message: after client tool results it answers with them; a request naming the editor calls the
    /// editor once, or twice for "two files"; otherwise it answers with a citation-free text.
    /// </summary>
    private sealed class ScriptedModel : IAgentModelClients, IChatClient
    {
        public ValueTask<AgentModel> GetAsync(AgentModelTarget target, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AgentModel(this, new() { ContextWindow = 200_000, MaximumOutputTokens = 128_000 }));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var usage = new UsageContent(new() { InputTokenCount = 100, OutputTokenCount = 10 });
            var last = messages.Last();
            var results = last.Contents.OfType<FunctionResultContent>().ToArray();
            // The user's text follows the run context the runtime puts before it.
            var question = messages.Where(x => x.Role == ChatRole.User).Select(x => x.Text).Last(x => !x.StartsWith("<runtime_note>", StringComparison.Ordinal));
            question = question[(question.LastIndexOf("</run_context>", StringComparison.Ordinal) is var end and >= 0 ? end + "</run_context>".Length : 0)..].Trim();
            if (results.Length == 0 && question.Contains("editor", StringComparison.Ordinal))
            {
                var paths = question.Contains("two files", StringComparison.Ordinal) ? new[] { "src/a.cs", "src/b.cs" } : ["src/a.cs"];
                yield return new(ChatRole.Assistant, "Opening.");
                yield return new(ChatRole.Assistant, [.. paths.Select((path, i) => (AIContent)new FunctionCallContent($"provider-{i}", "open_editor",
                    new Dictionary<string, object?> { ["path"] = path }))]);
                yield return new(ChatRole.Assistant, [usage]) { FinishReason = ChatFinishReason.ToolCalls };
                yield break;
            }
            var answer = results.Length > 0 ? "Opened " + string.Join(", ", results.Select(x => x.Result?.ToString())) + "." : "Answer to " + question;
            foreach (var part in answer.Chunk(8)) yield return new(ChatRole.Assistant, new string(part));
            yield return new(ChatRole.Assistant, [usage]) { FinishReason = ChatFinishReason.Stop };
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

internal sealed record SseEvent(string Event, string? Id, JsonElement Data);

internal sealed class SseReader(Stream stream)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly StreamReader _reader = new(stream, Encoding.UTF8);

    /// <summary>Comment lines, such as heartbeats, read so far.</summary>
    public int Comments { get; private set; }

    public async Task<SseEvent?> TryNextAsync()
    {
        string? name = null, id = null;
        List<string> data = [];
        while (await _reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Count > 0) return new(name ?? "message", id, JsonDocument.Parse(string.Join('\n', data)).RootElement);
                continue;
            }
            if (line[0] == ':') { Comments++; continue; }
            var colon = line.IndexOf(':');
            var (field, value) = colon < 0 ? (line, "") : (line[..colon], line[(colon + 1)..].TrimStart(' '));
            if (field == "event") name = value;
            else if (field == "id") id = value;
            else if (field == "data") data.Add(value);
        }
        return null;
    }
}
