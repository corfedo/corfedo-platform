using System.Security.Cryptography;
using Corfedo.Ai.Execution;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Hosting.Access;
using Corfedo.Testing.Hosting.Composition;
using Corfedo.Troupe.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Channel.Mcp.Tests.Ai;

/// <summary>
/// Corfedo AI over MCP in one workspace: an MCP server admitting OAuth credentials, the Gateway and AI API behind the operation transport in
/// process or over gRPC, a profile that Corfedo AI uses for MCP, and an executor process whose model answers by a script.
/// </summary>
internal sealed class McpAskFixture : IAsyncDisposable
{
    public const string AiScopes = "corfedo:ai:invoke corfedo:repositories:code:read offline_access";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public OAuthWorld World { get; private set; } = null!;
    public IssuerServer Issuer { get; private set; } = null!;
    public ApiServer Mcp { get; private set; } = null!;
    public Guid Profile { get; private set; }
    /// <summary>Lets runs of questions that name "later" go on.</summary>
    public TaskCompletionSource Later { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConversationReads _reads = new();
    private AccessTransport _transport = null!;
    private IHost? _executor;

    public static async Task<McpAskFixture> CreateAsync(bool remote)
    {
        var f = new McpAskFixture();
        try
        {
            f.World = await OAuthWorld.CreateAsync();
            await f.World.RegisterClientAsync("mcp-native");
            f.Issuer = await f.World.StartIssuerAsync();
            await using (var db = f.World.Identity.SystemDb())
            {
                f.Profile = await SeedProfileAsync(db, f.World.Identity.Tenant, f.World.Identity.Actor);
                db.AiTenantSettings.Add(new() { TenantId = f.World.Identity.Tenant, McpAgentEnabled = true, McpAgentProfileId = f.Profile, Revision = 1 });
                await db.SaveChangesAsync(Ct);
            }
            f._transport = await AccessTransport.StartAsync(f.World.Identity,
                (services, _) => services.AddSingleton<IInvocationObserver>(f._reads), channel: InvocationChannel.Mcp,
                profile: AccessTestHost.GatewayAndAiApi);
            f.Mcp = await f.World.StartApiAsync(resource: OAuthWorld.McpUri,
                overrides: builder => builder.ReplaceGateway(PlatformRole.Mcp, remote ? f._transport.RemoteCatalog : f._transport.LocalCatalog));
            await f.StartExecutorAsync();
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }

    /// <summary>An MCP connection of the workspace's actor with the given scopes.</summary>
    public Task<IssuedConnection> AuthorizeAsync(string scope = AiScopes) => McpHttp.AuthorizeAsync(World, Issuer, World.Identity.Tenant, scope);

    /// <summary>
    /// Completes when the next conversation read has returned, such as the read of the latest run a blocking ask_output follows: its watch
    /// then receives every later event of the run.
    /// </summary>
    public Task NextConversationReadAsync() => _reads.Next();

    /// <summary>Turns Corfedo AI for MCP on or off, keeping its profile.</summary>
    public async Task SetMcpAgentAsync(bool enabled)
    {
        await using var db = World.Identity.SystemDb();
        await db.AiTenantSettings.IgnoreQueryFilters().Where(x => x.TenantId == World.Identity.Tenant)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.McpAgentEnabled, enabled).SetProperty(s => s.Revision, s => s.Revision + 1), Ct);
    }

    // A provider connection and a profile with list_repositories; the key is never used, because the executor's model is the script.
    private static async Task<Guid> SeedProfileAsync(Corfedo.Data.Context.CorfedoDbContext db, Guid tenant, Guid actor)
    {
        using var encryption = new SecretEncryption("mcp-ask-test", new Dictionary<string, byte[]> { ["mcp-ask-test"] = RandomNumberGenerator.GetBytes(32) });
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
                Tools = ["list_repositories"], ModelCallBudget = 10, ToolCallsPerResponse = 4, OutputTokensPerCall = 1024, RunDeadlineSeconds = 900,
                MaximumDepth = 0, MaximumFanOut = 0, ContextThresholdPercent = 50
            }
        });
        await db.SaveChangesAsync();
        return profile.ProfileId;
    }

    private async Task StartExecutorAsync()
    {
        var execution = new AgentExecutionOptions { Lease = TimeSpan.FromSeconds(3), TransactionTimeout = TimeSpan.FromMilliseconds(900) };
        _executor = await AccessTestHost.BuildAsync(World.Database, TestOperations.Gateway, profile: AccessTestHost.AiExecutor, configuration: ProfileHost.Values(execution),
            overrides: builder =>
            {
                builder.ReplaceForTest<IAgentModelClients>(ProfileHost.Owner, ServiceDescriptor.Singleton<IAgentModelClients>(new ScriptedModel(Later)));
                builder.ReplaceGateway(PlatformRole.AiExecutor, new LocalGateway(_transport.Destination, Workloads.Caller(PlatformRole.AiExecutor)!));
            });
        await _executor.StartAsync(Ct);
    }

    public Corfedo.Data.Context.CorfedoDbContext TenantDb() => new(Corfedo.Data.DesignTime.ProductDatabaseOptions.Create(World.Database.ConnectionString),
        new() { Kind = Corfedo.Data.Execution.DatabaseAccessKind.Tenant, TenantId = World.Identity.Tenant, ActorId = World.Identity.Actor });

    public async ValueTask DisposeAsync()
    {
        Later.TrySetResult();
        if (_executor is not null) { await _executor.StopAsync(); _executor.Dispose(); }
        if (_transport is not null) await _transport.DisposeAsync();
        if (World is not null) await World.DisposeAsync();
    }

    // Observes unary operations only; a read signals when its handler has returned.
    private sealed class ConversationReads : IInvocationObserver
    {
        private TaskCompletionSource? _next;

        public Task Next() => (_next = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public IDisposable? Begin(OperationDescriptor descriptor) =>
            descriptor.Id == "ai.conversations.get" && Interlocked.Exchange(ref _next, null) is { } next ? new Returned(next) : null;

        private sealed class Returned(TaskCompletionSource next) : IDisposable
        {
            public void Dispose() => next.TrySetResult();
        }
    }

    /// <summary>
    /// Answers by the conversation's last message. A question naming "later" goes on once <see cref="Later"/> completes; then one naming
    /// "repositories" lists them and answers with the number of listings, and any other answers with the question.
    /// </summary>
    private sealed class ScriptedModel(TaskCompletionSource later) : IAgentModelClients, IChatClient
    {
        public ValueTask<AgentModel> GetAsync(AgentModelTarget target, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AgentModel(this, new() { ContextWindow = 200_000, MaximumOutputTokens = 128_000 }));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var usage = new UsageContent(new() { InputTokenCount = 100, OutputTokenCount = 10 });
            var results = messages.Last().Contents.OfType<FunctionResultContent>().ToArray();
            // The user's text follows the run context the runtime puts before it.
            var question = messages.Where(x => x.Role == ChatRole.User).Select(x => x.Text).Last(x => !x.StartsWith("<runtime_note>", StringComparison.Ordinal));
            question = question[(question.LastIndexOf("</run_context>", StringComparison.Ordinal) is var end and >= 0 ? end + "</run_context>".Length : 0)..].Trim();
            if (results.Length == 0 && question.Contains("later", StringComparison.Ordinal)) await later.Task.WaitAsync(cancellationToken);
            if (results.Length == 0 && question.Contains("repositories", StringComparison.Ordinal))
            {
                yield return new(ChatRole.Assistant, [new FunctionCallContent("provider-0", "list_repositories", new Dictionary<string, object?>())]);
                yield return new(ChatRole.Assistant, [usage]) { FinishReason = ChatFinishReason.ToolCalls };
                yield break;
            }
            var answer = results.Length > 0 ? $"Listed {results.Length} time." : "Answer to " + question;
            foreach (var part in answer.Chunk(8)) yield return new(ChatRole.Assistant, new string(part));
            yield return new(ChatRole.Assistant, [usage]) { FinishReason = ChatFinishReason.Stop };
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
