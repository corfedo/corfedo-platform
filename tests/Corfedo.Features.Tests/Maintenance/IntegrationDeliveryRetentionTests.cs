using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Maintenance;
using Corfedo.Testing.Execution;
using Corfedo.Work;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Maintenance;

[Trait("Category", "Integration")]
public sealed class IntegrationDeliveryRetentionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Requests_with_their_unanswered_reasons_replies_send_claims_and_ended_deliveries_older_than_thirty_days_are_deleted_by_database_time_and_open_deliveries_and_due_or_leased_requests_are_kept()
    {
        await using var f = await IdentityFixture.CreateAsync();
        var installation = await IntegrationTestData.InstallAsync(f);
        var teams = await IntegrationTestData.TeamsInstallAsync(f);
        await using var db = f.SystemDb();
        var now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(Ct);
        var message = await MessageAsync(f, db, now);
        Guid oldRequest = Guid.NewGuid(), recentRequest = Guid.NewGuid(), oldDue = Guid.NewGuid(), oldLeased = Guid.NewGuid();
        db.IntegrationInboundRecords.AddRange(Record(installation, oldRequest, now.AddDays(-31)), Record(installation, recentRequest, now.AddDays(-29)),
            Record(installation, oldDue, now.AddDays(-31)), Record(installation, oldLeased, now.AddDays(-31)));
        db.IntegrationInboundReplies.AddRange(new IntegrationInboundReply { InboundId = oldRequest, TenantId = installation.TenantId, CreatedAt = now.AddDays(-31) },
            new IntegrationInboundReply { InboundId = recentRequest, TenantId = installation.TenantId, CreatedAt = now.AddDays(-29) });
        db.IntegrationSends.AddRange(new IntegrationSend { OwnerId = oldRequest, Step = "failed", TenantId = installation.TenantId, StartedAt = now.AddDays(-31) },
            new IntegrationSend { OwnerId = recentRequest, Step = "failed", TenantId = installation.TenantId, StartedAt = now.AddDays(-29) });
        db.IntegrationInboundUnanswered.AddRange(
            new IntegrationInboundUnanswered { InboundId = oldRequest, Reason = IntegrationUnansweredReason.CannotPost, RecordedAt = now.AddDays(-31) },
            new IntegrationInboundUnanswered { InboundId = recentRequest, Reason = IntegrationUnansweredReason.EmptyQuestion, RecordedAt = now.AddDays(-29) });
        var oldDelivered = Delivery(f, db, installation, message, IntegrationDeliveryState.Delivered, now.AddDays(-31));
        var oldFailed = Delivery(f, db, installation, message, IntegrationDeliveryState.Failed, now.AddDays(-31));
        var oldOpen = Delivery(f, db, installation, message, IntegrationDeliveryState.Open, now.AddDays(-31));
        var recentDelivered = Delivery(f, db, installation, message, IntegrationDeliveryState.Delivered, now.AddDays(-29));
        var oldTeams = Delivery(f, db, teams, message, IntegrationDeliveryState.Delivered, now.AddDays(-31));
        var recentTeams = Delivery(f, db, teams, message, IntegrationDeliveryState.Failed, now.AddDays(-29));
        await db.SaveChangesAsync(Ct);
        // A request still due for processing, and one whose processing holds its lease, as Corfedo Work keeps them.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE channels.integration_inbound_records SET "Payload" = 'x', "DueAt" = {now} WHERE "InboundId" = {oldDue};
            UPDATE channels.integration_inbound_records SET "Payload" = 'x', "DueAt" = {now}, "LeaseOwner" = {Guid.NewGuid()}, "LeaseEpoch" = 1,
                "LeaseExpiresAt" = {now.AddMinutes(1)} WHERE "InboundId" = {oldLeased}
            """, Ct);
        Assert.Equal(new[] { oldDelivered, oldFailed, oldOpen, recentDelivered }.Order(), await IdsAsync(db, "SELECT \"RunId\" AS \"Value\" FROM channels.slack_deliveries"));

        var executor = new IntegrationDeliveryRetentionExecutor(db, new() { BatchSize = 1 });
        await using var jobs = await TestJobs.StartAsync(f.Database.ConnectionString);
        await using var job = await jobs.HoldAsync(cancellationToken: Ct);
        var result = (await executor.RunAsync(new(), job.Run, Ct)).Result!;

        Assert.Equal(JobResultKind.Completed, result.Kind);
        Assert.Equal(new[] { recentRequest, oldDue, oldLeased }.Order(), await IdsAsync(db, "SELECT \"InboundId\" AS \"Value\" FROM channels.integration_inbound_records"));
        Assert.Equal([recentRequest], await IdsAsync(db, "SELECT \"InboundId\" AS \"Value\" FROM channels.integration_inbound_replies"));
        Assert.Equal([recentRequest], await IdsAsync(db, "SELECT \"OwnerId\" AS \"Value\" FROM channels.integration_sends"));
        // A deleted request takes the reason it was not answered with it.
        Assert.Equal([recentRequest], await IdsAsync(db, "SELECT \"InboundId\" AS \"Value\" FROM channels.integration_inbound_unanswered"));
        Guid[] kept = [.. new[] { oldOpen, recentDelivered }.Order()];
        Assert.Equal(new[] { oldOpen, recentDelivered, recentTeams }.Order(), await IdsAsync(db, "SELECT \"RunId\" AS \"Value\" FROM channels.integration_deliveries"));
        // A deleted delivery takes its provider's record with it.
        Assert.Equal(kept, await IdsAsync(db, "SELECT \"RunId\" AS \"Value\" FROM channels.slack_deliveries"));
        Assert.Equal([recentTeams], await IdsAsync(db, "SELECT \"RunId\" AS \"Value\" FROM channels.teams_deliveries"));
        Assert.NotEqual(oldTeams, recentTeams);
    }

    private static async Task<Guid[]> IdsAsync(CorfedoDbContext db, string sql) =>
        [.. (await db.Database.SqlQueryRaw<Guid>(sql).ToListAsync(Ct)).Order()];

    private static IntegrationInboundRecord Record(IntegrationInstallation installation, Guid id, DateTimeOffset at) => new()
    {
        InboundId = id, AppId = installation.AppId, Provider = IntegrationProvider.Slack, Kind = IntegrationInboundKind.Event, DeduplicationKey = "Ev" + id.ToString("N"),
        TenantId = installation.TenantId, InstallationId = installation.InstallationId, ReceivedAt = at
    };

    // The conversation message the runs of the deliveries answer, with the profile version and provider connection a run references.
    private static async Task<ConversationMessage> MessageAsync(IdentityFixture f, CorfedoDbContext db, DateTimeOffset now)
    {
        var connection = new AiProviderConnection
        {
            ProviderConnectionId = Guid.NewGuid(), TenantId = f.Tenant, Name = "Anthropic", Settings = new AnthropicProviderSettings(),
            CredentialRef = new SecretStorage(db, f.EngineEncryption).AddTenant(f.Tenant,
                AiProviderCredential.SecretPurpose(AiProviderCredentialKind.ApiKey), AiProviderCredential.Serialize(new AiProviderApiKey { Key = "key" })), CreatedAt = now
        };
        var profile = new AgentProfile { ProfileId = Guid.NewGuid(), TenantId = f.Tenant, Name = "Default", CreatedAt = now };
        var conversation = new Conversation
        {
            ConversationId = Guid.NewGuid(), TenantId = f.Tenant, OwnerActorId = f.Actor, Source = ConversationSource.Slack, Title = "Index", MessageCount = 1,
            CreatedAt = now, LastActivityAt = now
        };
        var message = new ConversationMessage
        {
            MessageId = Guid.NewGuid(), TenantId = f.Tenant, ConversationId = conversation.ConversationId, AuthorActorId = f.Actor, ClientMessageId = Guid.NewGuid(),
            Ordinal = 1, Text = "Where is the index built?", ProfileId = profile.ProfileId, ProfileVersion = 1, CreatedAt = now
        };
        db.AddRange(connection, profile, new AgentProfileVersion
        {
            TenantId = f.Tenant, ProfileId = profile.ProfileId, Version = 1, ProviderConnectionId = connection.ProviderConnectionId, Model = "m",
            CreatedByActorId = f.Actor, CreatedAt = now
        }, conversation, message);
        await db.SaveChangesAsync(Ct);
        return message;
    }

    // A completed run with its delivery in the given state, last changed at the given time, and the delivery's record of its installation's provider.
    private static Guid Delivery(IdentityFixture f, CorfedoDbContext db, IntegrationInstallation installation, ConversationMessage message,
        IntegrationDeliveryState state, DateTimeOffset updated)
    {
        var run = new AgentRun
        {
            Id = Guid.NewGuid(), TenantId = f.Tenant, ConversationId = message.ConversationId, MessageId = message.MessageId, EffectiveActorId = f.Actor,
            ProfileId = message.ProfileId, ProfileVersion = 1, ProviderConnectionId = db.AiProviderConnections.Local.Single().ProviderConnectionId, Model = "m",
            Origin = AgentRunOrigin.Integration, ContinuityId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), ModelCallBudget = 10, ToolCallsPerResponse = 4,
            OutputTokensPerCall = 100, MaximumDepth = 1, MaximumFanOut = 1, ContextThresholdPercent = 50, Deadline = updated.AddMinutes(5),
            Outcome = AgentRunOutcome.Completed, CreatedAt = updated, CompletedAt = updated
        };
        var failed = state == IntegrationDeliveryState.Failed;
        db.AddRange(run, new IntegrationDelivery
        {
            RunId = run.Id, TenantId = f.Tenant, InstallationId = installation.InstallationId, InboundId = Guid.NewGuid(), ActorId = f.Actor,
            ConversationId = message.ConversationId, ExternalChannelId = "D0ADA", ExternalThreadId = "1.0", State = state, Attempts = failed ? 1 : 0,
            LastErrorCode = failed ? "channel_not_found" : null, LastFailedAt = failed ? updated : null, Revision = 1, CreatedAt = updated, UpdatedAt = updated
        });
        db.Add(installation.Provider == IntegrationProvider.Teams
            ? new TeamsDelivery
            {
                RunId = run.Id, TenantId = f.Tenant, RecipientUserId = "29:alex", ServiceUrl = "https://smba.example/teams/", Kind = TeamsConversationKind.Personal,
                State = TeamsDeliveryState.Finished
            }
            : new SlackDelivery { RunId = run.Id, TenantId = f.Tenant, RecipientUserId = "U0ADA", RecipientTeamId = installation.ExternalWorkspaceId });
        return run.Id;
    }
}
