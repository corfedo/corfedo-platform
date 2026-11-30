using System.Security.Cryptography;
using Corfedo.Data.Configuration;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Ai;

[Trait("Category", "Integration")]
public sealed class AiPersistenceTests : IAsyncLifetime
{
    private IdentityFixture _identity = null!;
    private Seeded _own = null!, _foreign = null!;

    private sealed record Seeded
    {
        public required Guid Connection { get; init; }
        public required Guid Profile { get; init; }
        public required Guid Conversation { get; init; }
        public required Guid Message { get; init; }
        public required Guid Run { get; init; }
        public required Guid Instance { get; init; }
        public required byte[] Tool { get; init; }
        public required Guid Workspace { get; init; }
    }

    public async ValueTask InitializeAsync()
    {
        _identity = await IdentityFixture.CreateAsync();
        _own = await SeedAsync(_identity.Tenant);
        _foreign = await SeedAsync(_identity.OtherTenant);
    }

    public ValueTask DisposeAsync() => _identity.DisposeAsync();

    private async Task<Seeded> SeedAsync(Guid tenant)
    {
        await using var db = _identity.TenantDb(tenant);
        using var encryption = new SecretEncryption("ai-test", new Dictionary<string, byte[]> { ["ai-test"] = RandomNumberGenerator.GetBytes(32) });
        var now = DateTimeOffset.UtcNow;
        var connection = new AiProviderConnection
        {
            ProviderConnectionId = Guid.NewGuid(), TenantId = tenant, Name = "Anthropic", Settings = new AnthropicProviderSettings(),
            CredentialRef = new SecretStorage(db, encryption).AddTenant(tenant,
                AiProviderCredential.SecretPurpose(AiProviderCredentialKind.ApiKey), AiProviderCredential.Serialize(new AiProviderApiKey { Key = "key" })),
            CreatedAt = now
        };
        var profile = new AgentProfile { ProfileId = Guid.NewGuid(), TenantId = tenant, Name = "Default", CreatedAt = now };
        var version = new AgentProfileVersion
        {
            TenantId = tenant, ProfileId = profile.ProfileId, Version = 1, ProviderConnectionId = connection.ProviderConnectionId, Model = "m",
            CreatedByActorId = _identity.Actor, CreatedAt = now
        };
        var conversation = new Conversation
        {
            ConversationId = Guid.NewGuid(), TenantId = tenant, OwnerActorId = _identity.Actor, Title = "t", MessageCount = 1, CreatedAt = now, LastActivityAt = now
        };
        var message = NewMessage(tenant, conversation.ConversationId, profile.ProfileId, 1);
        var run = NewRun(tenant, conversation.ConversationId, message.MessageId, profile.ProfileId, connection.ProviderConnectionId);
        var instance = new AgentInstance { AgentInstanceId = Guid.NewGuid(), TenantId = tenant, RunId = run.Id, Model = "m", Deadline = run.Deadline, CreatedAt = now };
        var tool = new AiToolDefinition { TenantId = tenant, Hash = RandomNumberGenerator.GetBytes(32), Name = "search_code", ParametersSchema = "{}", CreatedAt = now };
        var workspace = new Workspace { WorkspaceId = Guid.NewGuid(), TenantId = tenant, ConversationId = conversation.ConversationId, CreatedAt = now };
        db.AddRange(connection, profile, version, conversation, message, run, instance, tool, workspace);
        await db.SaveChangesAsync();
        return new()
        {
            Connection = connection.ProviderConnectionId, Profile = profile.ProfileId, Conversation = conversation.ConversationId, Message = message.MessageId,
            Run = run.Id, Instance = instance.AgentInstanceId, Tool = tool.Hash, Workspace = workspace.WorkspaceId
        };
    }

    private ConversationMessage NewMessage(Guid tenant, Guid conversation, Guid profile, int ordinal) => new()
    {
        MessageId = Guid.NewGuid(), TenantId = tenant, ConversationId = conversation, AuthorActorId = _identity.Actor, ClientMessageId = Guid.NewGuid(),
        Ordinal = ordinal, Text = "question", ProfileId = profile, ProfileVersion = 1, CreatedAt = DateTimeOffset.UtcNow
    };

    private AgentRun NewRun(Guid tenant, Guid conversation, Guid message, Guid profile, Guid connection) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenant, ConversationId = conversation, MessageId = message, EffectiveActorId = _identity.Actor, ProfileId = profile,
        ProfileVersion = 1, ProviderConnectionId = connection, Model = "m", Origin = AgentRunOrigin.Browser, ContinuityId = Guid.NewGuid(),
        CorrelationId = Guid.NewGuid(), ModelCallBudget = 10, ToolCallsPerResponse = 4, OutputTokensPerCall = 100, MaximumDepth = 1, MaximumFanOut = 1,
        ContextThresholdPercent = 50, Deadline = DateTimeOffset.UtcNow.AddMinutes(5), FinalCallsReserved = 1, CreatedAt = DateTimeOffset.UtcNow
    };

    private AgentRun Run(Guid tenant, Seeded seeded, Guid message) => NewRun(tenant, seeded.Conversation, message, seeded.Profile, seeded.Connection);

    [Fact]
    public async Task Ai_rows_are_tenant_owned_and_filtered()
    {
        await using var a = _identity.TenantDb();
        await using var system = _identity.SystemDb();
        Assert.Equal(_own.Run, (await a.AgentRuns.SingleAsync(TestContext.Current.CancellationToken)).Id);
        Assert.Equal(_own.Conversation, (await a.Conversations.SingleAsync(TestContext.Current.CancellationToken)).ConversationId);
        Assert.Empty(await system.AgentRuns.ToListAsync(TestContext.Current.CancellationToken));
        Assert.All(a.Model.GetEntityTypes().Where(x => x.ClrType.Namespace == typeof(AgentRun).Namespace),
            x => Assert.Equal(PersistenceClassification.TenantOwned, x.ClassificationOf()));
    }

    [Theory]
    [InlineData("run-message")] [InlineData("message-profile")] [InlineData("instance-run")] [InlineData("run-tool")] [InlineData("workspace-file-run")]
    public async Task PostgreSQL_rejects_foreign_relationships(string relationship)
    {
        await using var db = _identity.TenantDb();
        var tenant = _identity.Tenant;
        Guid otherConversation = Guid.Empty;
        if (relationship == "workspace-file-run")
        {
            var conversation = new Conversation { ConversationId = Guid.NewGuid(), TenantId = tenant, OwnerActorId = _identity.Actor, Title = "other",
                CreatedAt = DateTimeOffset.UtcNow, LastActivityAt = DateTimeOffset.UtcNow };
            db.Add(conversation); await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            otherConversation = conversation.ConversationId;
        }
        // Unique indexes on the target would fire before the foreign key: the conversation's active run and the foreign run's root.
        if (relationship == "run-message")
            await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Completed).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow),
                TestContext.Current.CancellationToken);
        if (relationship == "instance-run")
        {
            await using var foreign = _identity.TenantDb(_identity.OtherTenant);
            await foreign.AgentInstances.ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        }
        object invalid = relationship switch
        {
            "run-message" => NewRun(tenant, _own.Conversation, _foreign.Message, _own.Profile, _own.Connection),
            "message-profile" => NewMessage(tenant, _own.Conversation, _foreign.Profile, 2),
            "instance-run" => new AgentInstance { AgentInstanceId = Guid.NewGuid(), TenantId = tenant, RunId = _foreign.Run, Model = "m", CreatedAt = DateTimeOffset.UtcNow },
            "run-tool" => new AgentRunTool { TenantId = tenant, RunId = _own.Run, Ordinal = 0, ToolDefinitionHash = _foreign.Tool },
            // A file of another conversation's workspace cannot reference this conversation's run.
            "workspace-file-run" => new WorkspaceFile { TenantId = tenant, ConversationId = otherConversation, WorkspaceId = _own.Workspace, Path = "a.md", Version = 1,
                MediaType = "text/markdown", ContentHash = new byte[32], RunId = _own.Run, CreatedAt = DateTimeOffset.UtcNow },
            _ => throw new InvalidOperationException()
        };
        db.Add(invalid);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public async Task A_conversation_has_at_most_one_nonterminal_run()
    {
        await using var db = _identity.TenantDb();
        var message = NewMessage(_identity.Tenant, _own.Conversation, _own.Profile, 2);
        db.Add(message);
        db.Add(Run(_identity.Tenant, _own, message.MessageId));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        db.ChangeTracker.Clear();
        await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Completed).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        db.Add(message); db.Add(Run(_identity.Tenant, _own, message.MessageId));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Journal_payloads_are_stored_as_the_serializer_text_with_their_kind_and_schema_version()
    {
        await using (var db = _identity.TenantDb())
        {
            db.AgentStreamEvents.Add(new()
            {
                TenantId = _identity.Tenant, RunId = _own.Run, Sequence = 1,
                Payload = new RunStateChangedEvent { Status = AgentRunStatus.Terminal, Outcome = AgentRunOutcome.CompletedBudgetLimited }, CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var check = _identity.TenantDb();
        var stored = await check.AgentStreamEvents.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal((AgentEventKind.StateChanged, (short)1), (stored.Kind, stored.SchemaVersion));
        Assert.Equal(new RunStateChangedEvent { Status = AgentRunStatus.Terminal, Outcome = AgentRunOutcome.CompletedBudgetLimited }, stored.Payload);
        // Readers can pass the stored text on unchanged: it is the serializer's output, discriminator first.
        var json = await check.Database.SqlQueryRaw<string>("SELECT \"Payload\" AS \"Value\" FROM ai.events").SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal("""{"kind":"state_changed","status":"terminal","outcome":"completed_budget_limited"}""", json);
    }
}
