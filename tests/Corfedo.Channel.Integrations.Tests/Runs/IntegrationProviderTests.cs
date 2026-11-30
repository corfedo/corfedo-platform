using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Inbound;
using Corfedo.Channel.Integrations.Inbound.Inbox;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Execution;
using Corfedo.Features.Integrations.Conversations;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Slack;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using IntegrationInboundKind = Corfedo.Contracts.Integrations.IntegrationInboundKind;
using IntegrationProviderKind = Corfedo.Contracts.Integrations.IntegrationProviderKind;
using IntegrationQuestionSource = Corfedo.Contracts.Integrations.IntegrationQuestionSource;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;
using static Corfedo.Channel.Integrations.Tests.Slack.Relay.SlackRelayTests;

namespace Corfedo.Channel.Integrations.Tests.Runs;

/// <summary>
/// Requests and deliveries reach the provider of their record or installation. A process without that provider ends them as failed with
/// <see cref="IntegrationErrorCodes.ProviderUnavailable"/>. Sessions, bindings and deliveries take a Teams conversation ID with an empty thread.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IntegrationProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A personal chat's conversation ID as Teams sends it: 131 characters.
    private static readonly string TeamsChat = "a:1" + new string('x', 128);

    [Fact]
    public async Task A_request_of_a_provider_the_process_does_not_compose_fails_with_its_code()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await IntegrationTestData.TeamsInstallAsync(fixture);

        Guid inboundId;
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = new CorfedoDbContext(scope.ServiceProvider.GetRequiredService<DbContextOptions<CorfedoDbContext>>(),
                         new DatabaseAccessScope { Kind = DatabaseAccessKind.System }))
        {
            Assert.True(await IntegrationInbox.RecordAsync(db, scope.ServiceProvider.GetRequiredService<IWorkSignals>(), new()
            {
                AppId = installation.AppId, Provider = IntegrationProviderKind.Teams, Kind = IntegrationInboundKind.Activity,
                DeduplicationKey = TeamsChat + ":1763913600000", TenantId = installation.TenantId, Question = IntegrationQuestionSource.DirectMessage,
                Payload = """{"type":"message","text":"Where is the index built?"}"""
            }, DateTimeOffset.UtcNow, Ct));
            inboundId = await db.IntegrationInboundRecords.Select(x => x.InboundId).SingleAsync(Ct);
        }

        await InboundEndedAsync(host, inboundId);
        await using var check = fixture.SystemDb();
        var record = await check.IntegrationInboundRecords.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(((IntegrationInboundFailure?)IntegrationInboundFailure.ProcessingFailed, IntegrationErrorCodes.ProviderUnavailable, (string?)null),
            (record.Failure, record.FailureCode, record.Payload));
        Assert.Empty(slack.Calls);
    }

    [Fact]
    public async Task A_teams_conversation_keys_a_session_binding_and_delivery_and_a_delivery_without_its_provider_fails_with_its_code()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await IntegrationTestData.TeamsInstallAsync(fixture);
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var session = new IntegrationSessionKey { TenantId = fixture.Tenant, InstallationId = installation.InstallationId, ChannelId = TeamsChat, ThreadId = "" };
        var (conversationId, runId) = (Guid.NewGuid(), Guid.NewGuid());
        var lease = await InboundProcessing.ClaimAsync(host, new()
        {
            InboundId = Guid.NewGuid(), AppId = installation.AppId, Provider = Corfedo.Contracts.Integrations.IntegrationProviderKind.Teams,
            Kind = Corfedo.Contracts.Integrations.IntegrationInboundKind.Activity, TenantId = installation.TenantId, InstallationId = installation.InstallationId,
            Payload = "{}"
        });
        var inboundId = lease.Key;
        Assert.True(await invoker.InvokeSystemAsync(new EnterIntegrationSession
            { Session = session, Lease = lease, AppId = installation.AppId, Payload = "{}" }, Ct));

        var thread = new ExternalThread { InstallationId = installation.InstallationId, ChannelId = TeamsChat, ThreadId = "", ActorId = fixture.Actor };
        var now = DateTimeOffset.UtcNow;
        await using (var db = fixture.TenantDb())
        {
            db.Conversations.Add(new()
            {
                ConversationId = conversationId, TenantId = fixture.Tenant, OwnerActorId = fixture.Actor, Source = ConversationSource.Teams, Title = "Index",
                CreatedAt = now, LastActivityAt = now
            });
            await db.SaveChangesAsync(Ct);
            await ConversationBindings.BindAsync(db, fixture.Tenant, thread, conversationId, installation.AccessRevision, now, Ct);
        }
        Assert.Equal(conversationId, await invoker.InvokeSystemAsync(new FindConversationBinding
            { TenantId = fixture.Tenant, Thread = thread, AccessRevision = installation.AccessRevision }, Ct));

        // The delivery is due for the relay of a process that composes Slack only.
        await using (var db = fixture.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            db.IntegrationDeliveries.Add(new()
            {
                RunId = runId, TenantId = fixture.Tenant, InstallationId = installation.InstallationId, InboundId = inboundId, ActorId = fixture.Actor,
                ConversationId = conversationId, ExternalChannelId = TeamsChat, ExternalThreadId = "", State = IntegrationDeliveryState.Open, Revision = 1, CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync(Ct);
            await host.Services.GetRequiredService<DeliveryLeases>().ScheduleAsync(db, runId, Due.Now, Ct);
            await transaction.CommitAsync(Ct);
        }

        await EndedAsync(fixture, runId, IntegrationDeliveryState.Failed);
        await using var check = fixture.TenantDb();
        var delivery = await check.IntegrationDeliveries.SingleAsync(Ct);
        Assert.Equal((TeamsChat, "", 1, IntegrationErrorCodes.ProviderUnavailable), (delivery.ExternalChannelId, delivery.ExternalThreadId, delivery.Attempts,
            delivery.LastErrorCode));
        // The delivery's run does not exist, so its session is handed on.
        Assert.False(await check.IntegrationSessions.AnyAsync(Ct));
        Assert.Empty(slack.Calls);
    }
}
