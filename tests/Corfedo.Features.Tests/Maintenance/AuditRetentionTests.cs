using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Features.Maintenance;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Execution;
using Corfedo.Work;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Features.Tests.Maintenance;

[Trait("Category", "Integration")]
public sealed class AuditRetentionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Events_before_the_cutoff_leave_with_their_references_in_batches_and_the_cutoff_itself_is_kept()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using var db = f.SystemDb();
        var cutoff = await NowAsync(db) - TimeSpan.FromDays(30);
        var kept = new[] { await EventAsync(db, f.Tenant, cutoff), await EventAsync(db, f.Tenant, cutoff.AddSeconds(1)), await EventAsync(db, null, cutoff.AddDays(1)) };
        Guid[] removed =
        [
            await EventAsync(db, f.Tenant, cutoff.AddTicks(-10)), await EventAsync(db, f.OtherTenant, cutoff.AddDays(-1)), await EventAsync(db, null, cutoff.AddDays(-2)),
            await EventAsync(db, f.Tenant, cutoff.AddDays(-40)), await EventAsync(db, f.OtherTenant, cutoff.AddDays(-365))
        ];

        var (events, runs) = await AuditRetentionExecutor.ApplyAsync(db, cutoff, batchSize: 2, Ct);

        Assert.Equal((removed.Length, 0L), (events, runs));
        Assert.Equal(kept.Order(), await IdsAsync(db, """SELECT "AuditEventId" AS "Value" FROM audit.events"""));
        Assert.Equal(kept.Order(), await IdsAsync(db, """SELECT DISTINCT "AuditEventId" AS "Value" FROM audit.event_references"""));
    }

    [Fact]
    public async Task Ended_runs_before_the_cutoff_lose_their_address_and_user_agent_and_keep_everything_else()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using var db = f.SystemDb();
        var now = await NowAsync(db);
        var cutoff = now - TimeSpan.FromDays(30);
        var message = await MessageAsync(f, db, now.AddDays(-60));
        var old = Run(f, db, message, cutoff.AddDays(-1), ended: true);
        var atCutoff = Run(f, db, message, cutoff, ended: true);
        var running = Run(f, db, message, cutoff.AddDays(-2), ended: false);
        var older = Run(f, db, message, cutoff.AddDays(-20), ended: true);
        await db.SaveChangesAsync(Ct);

        var (_, runs) = await AuditRetentionExecutor.ApplyAsync(db, cutoff, batchSize: 1, Ct);

        Assert.Equal(2, runs);
        // The unbound System context's filters hide tenant rows, so the runs are read directly.
        var stored = (await db.Database.SqlQuery<StoredRun>($"""
            SELECT "Id", "NetworkAddress", "UserAgent", "ClientName", "ClientVersion", "Outcome" FROM ai.runs
            """).ToListAsync(Ct)).ToDictionary(x => x.Id);
        foreach (var id in new[] { old, older })
            Assert.Equal(new StoredRun(id, null, null, "client", "1.0", AgentRunOutcome.Completed), stored[id]);
        Assert.Equal(new StoredRun(atCutoff, "203.0.113.7", "Browser/1.0", "client", "1.0", AgentRunOutcome.Completed), stored[atCutoff]);
        Assert.Equal(new StoredRun(running, "203.0.113.7", "Browser/1.0", "client", "1.0", null), stored[running]);
    }

    private sealed record StoredRun(Guid Id, string? NetworkAddress, string? UserAgent, string? ClientName, string? ClientVersion, AgentRunOutcome? Outcome);

    [Fact]
    public async Task Without_a_retention_the_job_removes_nothing()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using var db = f.SystemDb();
        var old = await EventAsync(db, f.Tenant, (await NowAsync(db)).AddYears(-5));

        await using var jobs = await TestJobs.StartAsync(f.Database.ConnectionString);
        await using var job = await jobs.HoldAsync(cancellationToken: Ct);
        var result = await new AuditRetentionExecutor(db, new(), NullLogger<AuditRetentionExecutor>.Instance).RunAsync(new(), job.Run, Ct);

        Assert.Equal(JobResultKind.Completed, result.Result!.Kind);
        Assert.Equal([old], await IdsAsync(db, """SELECT "AuditEventId" AS "Value" FROM audit.events"""));
    }

    [Fact]
    public async Task The_job_keeps_the_configured_retention_by_database_time()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using var db = f.SystemDb();
        var now = await NowAsync(db);
        var recent = await EventAsync(db, f.Tenant, now.AddDays(-29));
        await EventAsync(db, f.Tenant, now.AddDays(-31));

        var options = new AuditRetentionOptions { Retention = TimeSpan.FromDays(30) };
        await using var jobs = await TestJobs.StartAsync(f.Database.ConnectionString);
        await using var job = await jobs.HoldAsync(cancellationToken: Ct);
        var result = await new AuditRetentionExecutor(db, options, NullLogger<AuditRetentionExecutor>.Instance).RunAsync(new(), job.Run, Ct);

        Assert.Equal(JobResultKind.Completed, result.Result!.Kind);
        Assert.Equal([recent], await IdsAsync(db, """SELECT "AuditEventId" AS "Value" FROM audit.events"""));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(1.0, true)]
    [InlineData(30.0, true)]
    [InlineData(0.99, false)]
    [InlineData(0.0, false)]
    public void Retention_is_unset_or_at_least_one_day(double? days, bool valid)
    {
        var options = new AuditRetentionOptions { Retention = days is { } value ? TimeSpan.FromDays(value) : null };
        if (valid) options.Validate();
        else Assert.Throws<InvalidOperationException>(options.Validate);
    }

    // An installation passes an unset optional value as an empty variable, which keeps every row.
    [Theory]
    [InlineData("30.00:00:00", 30.0)]
    [InlineData("", null)]
    public void An_empty_retention_binds_as_unset(string value, double? days)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Audit:Retention"] = value }).Build();
        Assert.Equal(days is { } d ? TimeSpan.FromDays(d) : (TimeSpan?)null, Runtime.Configuration.Settings.Bind<AuditRetentionOptions>(configuration).Retention);
    }


    private static Task<DateTimeOffset> NowAsync(CorfedoDbContext db) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(Ct);

    private static async Task<Guid[]> IdsAsync(CorfedoDbContext db, string sql) =>
        [.. (await db.Database.SqlQueryRaw<Guid>(sql).ToArrayAsync(Ct)).Order()];

    // An engine-source event with its subject reference and one more reference, as the writer stores them.
    private static async Task<Guid> EventAsync(CorfedoDbContext db, Guid? tenant, DateTimeOffset at)
    {
        var id = Guid.CreateVersion7();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO audit.events ("AuditEventId", "CreatedAt", "TenantId", "Action", "ChangeSetId", "ActorId", "Source", "SourceName",
                "NetworkAddress", "UserAgent", "SubjectKind", "SubjectKey")
            VALUES ({id}, {at}, {tenant}, 'engine.node.admit', {Guid.NewGuid()}, {Guid.NewGuid()}, 6, '', '203.0.113.7', 'Browser/1.0', 18, {id.ToString()});
            INSERT INTO audit.event_references ("AuditEventId", "Role", "Kind", "Key", "TenantId", "CreatedAt")
            VALUES ({id}, 1, 18, {id.ToString()}, {tenant}, {at}), ({id}, 3, 1, {Guid.NewGuid().ToString()}, {tenant}, {at});
            """, Ct);
        return id;
    }

    private static async Task<ConversationMessage> MessageAsync(IdentityFixture f, CorfedoDbContext db, DateTimeOffset at)
    {
        var connection = new AiProviderConnection
        {
            ProviderConnectionId = Guid.NewGuid(), TenantId = f.Tenant, Name = "Anthropic", Settings = new AnthropicProviderSettings(),
            CredentialRef = new SecretStorage(db, f.EngineEncryption).AddTenant(f.Tenant,
                AiProviderCredential.SecretPurpose(AiProviderCredentialKind.ApiKey), AiProviderCredential.Serialize(new AiProviderApiKey { Key = "key" })), CreatedAt = at
        };
        var profile = new AgentProfile { ProfileId = Guid.NewGuid(), TenantId = f.Tenant, Name = "Default", CreatedAt = at };
        var conversation = new Conversation
        {
            ConversationId = Guid.NewGuid(), TenantId = f.Tenant, OwnerActorId = f.Actor, Source = ConversationSource.Web, Title = "Index", MessageCount = 1,
            CreatedAt = at, LastActivityAt = at
        };
        var message = new ConversationMessage
        {
            MessageId = Guid.NewGuid(), TenantId = f.Tenant, ConversationId = conversation.ConversationId, AuthorActorId = f.Actor, ClientMessageId = Guid.NewGuid(),
            Ordinal = 1, Text = "Where is the index built?", ProfileId = profile.ProfileId, ProfileVersion = 1, CreatedAt = at
        };
        db.AddRange(connection, profile, new AgentProfileVersion
        {
            TenantId = f.Tenant, ProfileId = profile.ProfileId, Version = 1, ProviderConnectionId = connection.ProviderConnectionId, Model = "m",
            CreatedByActorId = f.Actor, CreatedAt = at
        }, conversation, message);
        await db.SaveChangesAsync(Ct);
        return message;
    }

    private static Guid Run(IdentityFixture f, CorfedoDbContext db, ConversationMessage message, DateTimeOffset created, bool ended)
    {
        var run = new AgentRun
        {
            Id = Guid.NewGuid(), TenantId = f.Tenant, ConversationId = message.ConversationId, MessageId = message.MessageId, EffectiveActorId = f.Actor,
            ProfileId = message.ProfileId, ProfileVersion = 1, ProviderConnectionId = db.AiProviderConnections.Local.Single().ProviderConnectionId, Model = "m",
            Origin = AgentRunOrigin.Browser, ContinuityId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), ModelCallBudget = 10, ToolCallsPerResponse = 4,
            OutputTokensPerCall = 100, MaximumDepth = 1, MaximumFanOut = 1, ContextThresholdPercent = 50, Deadline = created.AddMinutes(5),
            NetworkAddress = "203.0.113.7", UserAgent = "Browser/1.0", ClientName = "client", ClientVersion = "1.0", CreatedAt = created,
            Outcome = ended ? AgentRunOutcome.Completed : null, CompletedAt = ended ? created.AddMinutes(1) : null
        };
        db.Add(run);
        return run.Id;
    }
}
