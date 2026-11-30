using Corfedo.Channel.Integrations.Inbound.Inbox;
using Corfedo.Channel.Integrations.Slack.Inbound;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Execution;
using Corfedo.Features.Integrations.Inbox;
using Corfedo.Testing.Slack;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using IntegrationInboundKind = Corfedo.Contracts.Integrations.IntegrationInboundKind;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;

namespace Corfedo.Channel.Integrations.Tests.Runs;

/// <summary>
/// Requests whose processing ends without a result: one that gives up keeps its failure with the code for delivery health, and one claimed
/// once it counts as abandoned ends without being processed. Either ends with its lease and keeps no request body.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IntegrationInboundFailureRecordTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_request_whose_processing_fails_for_good_is_recorded_with_slacks_code_and_the_requester_is_told()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace", "Ada"));
        // Slack refuses the link prompt's lookup with an error that a retry does not change.
        slack.Inject("users.info", SlackFault.Error("user_not_visible"));
        var message = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0", threadTs: "0.5"));

        var inboundId = await RecordAsync(host, installation, message.Payload, DateTimeOffset.UtcNow);

        await slack.WaitUntilAsync(() => slack.Ephemerals.Count == 1, TimeSpan.FromSeconds(30));
        var notice = Assert.Single(slack.Ephemerals);
        Assert.Equal(("D0ADA", "U0ADA", "0.5", SlackInbound.FailedText), (notice.Channel, notice.User, notice.ThreadTs, notice.Text));
        await InboundEndedAsync(host, inboundId);
        Assert.Single(slack.CallsTo("users.info"));
        await using var check = fixture.SystemDb();
        var record = await check.IntegrationInboundRecords.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((inboundId, (IntegrationInboundFailure?)IntegrationInboundFailure.ProcessingFailed, "user_not_visible", (string?)null),
            (record.InboundId, record.Failure, record.FailureCode, record.Payload));
        Assert.False(await check.IntegrationInboundUnanswered.AnyAsync(Ct));
        Assert.False(await check.IntegrationLinkRequests.IgnoreQueryFilters().AnyAsync(Ct));
    }

    [Fact]
    public async Task A_request_claimed_once_it_counts_as_abandoned_ends_as_abandoned_without_being_processed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace", "Ada"));
        var message = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));

        // Received, and due, longer ago than processing tries a request, as after the integrations role was down.
        var calls = slack.Calls.Count;
        var inboundId = await RecordAsync(host, installation, message.Payload,
            DateTimeOffset.UtcNow - IntegrationInboundSchedule.Abandoned - TimeSpan.FromSeconds(1));

        await InboundEndedAsync(host, inboundId);
        Assert.Equal(calls, slack.Calls.Count);
        await using var check = fixture.SystemDb();
        var record = await check.IntegrationInboundRecords.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(((IntegrationInboundFailure?)IntegrationInboundFailure.Abandoned, (string?)null, (string?)null), (record.Failure, record.FailureCode, record.Payload));
        Assert.False(await check.IntegrationLinkRequests.IgnoreQueryFilters().AnyAsync(Ct));
    }

    // Records the question as ingress does, received and due at the given time; the commit wakes the integrations process.
    private static async Task<Guid> RecordAsync(IHost host, IntegrationInstallation installation, string payload, DateTimeOffset receivedAt)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = new CorfedoDbContext(scope.ServiceProvider.GetRequiredService<DbContextOptions<CorfedoDbContext>>(),
            new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        Assert.True(await IntegrationInbox.RecordAsync(db, scope.ServiceProvider.GetRequiredService<IWorkSignals>(),
            new()
            {
                AppId = installation.AppId, Provider = Corfedo.Contracts.Integrations.IntegrationProviderKind.Slack, Kind = IntegrationInboundKind.Event, DeduplicationKey = "Ev1", TenantId = installation.TenantId,
                Question = Corfedo.Contracts.Integrations.IntegrationQuestionSource.DirectMessage, Payload = payload
            },
            receivedAt, Ct));
        return await db.IntegrationInboundRecords.Select(x => x.InboundId).SingleAsync(Ct);
    }
}
