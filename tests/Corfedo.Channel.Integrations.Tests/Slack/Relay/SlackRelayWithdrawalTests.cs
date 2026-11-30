using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Slack.Relay;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;
using static Corfedo.Channel.Integrations.Tests.Slack.Relay.SlackRelayTests;

namespace Corfedo.Channel.Integrations.Tests.Slack.Relay;

/// <summary>
/// Deleting a conversation from Web while its Slack delivery is open: the integrations role withdraws the delivery on the deletion event, and the
/// relay closes the answer in progress with a note instead of posting the rest or an undelivered message.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SlackRelayWithdrawalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SlackRelayOptions Options = new()
    {
        Append = TimeSpan.FromMilliseconds(300), Status = TimeSpan.FromMilliseconds(100), Update = TimeSpan.FromMilliseconds(100), StatusRefresh = TimeSpan.FromMinutes(1)
    };

    private static readonly IntegrationRelayOptions Relay = RelayPolicy with { FailureBackoff = TimeSpan.FromMinutes(1) };

    // An executor runs the root agent, so the run ends only when it stops; the relay learns of the deletion from its lease's cancellation request.
    [Fact]
    public async Task A_deletion_while_the_answer_streams_closes_the_stream_with_a_note_and_hands_the_thread_on_at_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, Options, Relay);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        await RunningAsync(fixture, host, run);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);

        await DeleteAsync(fixture, host, run);
        await EndedAsync(fixture, run, IntegrationDeliveryState.Withdrawn);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = " is built by the indexer." });

        var stream = Assert.Single(slack.Streams);
        Assert.Equal(("The index\n\n" + SlackRelayDelivery.DeletedNote, SlackStreamState.Stopped), (stream.Text, stream.State));
        Assert.Empty(slack.Messages);
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);
        await using (var db = fixture.TenantDb())
        {
            var delivery = await db.IntegrationDeliveries.SingleAsync(Ct);
            Assert.Equal((0, (bool?)null), (delivery.Attempts, delivery.Answered));
            // Its lease ended with nothing due.
            var lease = await DeliveryLeaseAsync(host, run);
            Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), (lease.ExpiresAt, lease.DueAt));
            Assert.NotNull(delivery.WithdrawnAt);
            Assert.Null((await db.SlackDeliveries.SingleAsync(Ct)).Title);
            // The thread moves on although the deleted conversation's run has not ended.
            Assert.Null((await db.AgentRuns.SingleAsync(Ct)).Outcome);
            Assert.False(await db.IntegrationSessions.AnyAsync(Ct));
        }

        // The thread's next message starts a new conversation.
        var reply = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "And the shards?", "2.0", threadTs: "1.0"));
        await using var check = fixture.TenantDb();
        Assert.NotEqual(await ConversationOfAsync(check, run), await ConversationOfAsync(check, reply));
    }

    // The stream Slack starts while the withdrawal arrives is still recorded, so it closes with the note instead of staying open.
    [Fact]
    public async Task A_deletion_while_the_stream_starts_closes_the_started_stream_with_the_note()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, Options, Relay);
        var installation = await SetUpAsync(fixture, host, slack);
        slack.Inject("chat.startStream", SlackFault.Delay(TimeSpan.FromSeconds(8)));
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await RunningAsync(fixture, host, run);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.CallsTo("chat.startStream").Count == 1);

        await DeleteAsync(fixture, host, run);
        for (var deadline = DateTime.UtcNow.AddSeconds(20); ; await Task.Delay(50, Ct))
        {
            await using var db = fixture.TenantDb();
            if (await db.IntegrationDeliveries.AnyAsync(x => x.RunId == run && x.WithdrawnAt != null, Ct)) break;
            Assert.True(DateTime.UtcNow < deadline, "The delivery was not withdrawn.");
        }
        // The withdrawal arrived while Slack was starting the stream.
        Assert.Empty(slack.Streams);
        await EndedAsync(fixture, run, IntegrationDeliveryState.Withdrawn);

        var stream = Assert.Single(slack.Streams);
        Assert.Equal(("The index\n\n" + SlackRelayDelivery.DeletedNote, SlackStreamState.Stopped), (stream.Text, stream.State));
        Assert.Empty(slack.CallsTo("chat.appendStream"));
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);
    }

    // A delivery whose withdrawal has not arrived, or never arrives for it, such as one recorded again after the deletion was handled, learns of
    // the deletion from the conversation read when its run ends; it closes with the note at once instead of failing.
    [Fact]
    public async Task A_deletion_the_relay_reads_before_any_withdrawal_closes_with_the_note_at_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, Options, Relay);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);

        // Deleted without the deletion event, so no withdrawal reaches the delivery.
        await using (var db = fixture.TenantDb())
        {
            var conversation = await db.Conversations.SingleAsync(Ct);
            conversation.State = ConversationState.Deleted;
            await db.SaveChangesAsync(Ct);
        }
        var started = DateTime.UtcNow;
        await CompleteAsync(fixture, run, AgentRunOutcome.Cancelled);
        await EndedAsync(fixture, run, IntegrationDeliveryState.Withdrawn);

        Assert.True(DateTime.UtcNow - started < Relay.FailureBackoff);
        Assert.Equal(("The index\n\n" + SlackRelayDelivery.DeletedNote, SlackStreamState.Stopped),
            (Assert.Single(slack.Streams).Text, Assert.Single(slack.Streams).State));
        Assert.Empty(slack.Messages);
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);
        await using var check = fixture.TenantDb();
        var delivery = await check.IntegrationDeliveries.SingleAsync(Ct);
        Assert.Equal((0, (string?)null), (delivery.Attempts, delivery.LastErrorCode));
        Assert.NotNull(delivery.WithdrawnAt);
        Assert.False(await check.IntegrationSessions.AnyAsync(Ct));
    }

    // A delivery that waits for its next attempt is claimed at once and ends without showing anything more.
    [Fact]
    public async Task A_delivery_waiting_for_its_next_attempt_is_withdrawn_at_once_without_slack_calls()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, Options, Relay);
        var installation = await SetUpAsync(fixture, host, slack);
        // The first attempt's first call stays rate limited through its retries.
        slack.Inject("agents.sessions.setStatus", SlackFault.RateLimited(TimeSpan.Zero), times: 5);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        for (var deadline = DateTime.UtcNow.AddSeconds(20); ; await Task.Delay(50, Ct))
        {
            await using var db = fixture.TenantDb();
            if (await db.IntegrationDeliveries.AnyAsync(x => x.RunId == run && x.Attempts == 1, Ct)) break;
            Assert.True(DateTime.UtcNow < deadline, "The first attempt did not fail.");
        }
        var calls = slack.Calls.Count;

        await DeleteAsync(fixture, host, run);
        await EndedAsync(fixture, run, IntegrationDeliveryState.Withdrawn);

        Assert.Equal(calls, slack.Calls.Count);
        Assert.Empty(slack.Messages);
        Assert.Empty(slack.Streams);
    }

    // The purge of the conversation leaves the withdrawn delivery, the integrations area's record of the question.
    [Fact]
    public async Task A_withdrawn_delivery_outlives_the_purge_of_its_conversation()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, Options, Relay);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);
        await DeleteAsync(fixture, host, run);
        await EndedAsync(fixture, run, IntegrationDeliveryState.Withdrawn);
        Guid conversation;
        await using (var db = fixture.TenantDb()) conversation = await ConversationOfAsync(db, run);

        Assert.True(await host.Invoker.InvokeSystemAsync(new Corfedo.Ai.Conversations.PurgeConversation { TenantId = fixture.Tenant, ConversationId = conversation }, Ct));

        await using var check = fixture.TenantDb();
        Assert.False(await check.AgentRuns.AnyAsync(Ct));
        var delivery = await check.IntegrationDeliveries.SingleAsync(Ct);
        Assert.Equal((IntegrationDeliveryState.Withdrawn, conversation), (delivery.State, delivery.ConversationId));
        Assert.Equal(SlackDeliveryState.Streaming, (await check.SlackDeliveries.SingleAsync(Ct)).State);
    }

    // Deletes the run's conversation from Web, as its owner.
    private static async Task DeleteAsync(IdentityFixture fixture, IntegrationHosts host, Guid run)
    {
        Guid conversation;
        await using (var db = fixture.TenantDb()) conversation = await ConversationOfAsync(db, run);
        await host.Invoker.InvokeAsync(new DeleteConversationRequest { ConversationId = conversation },
            new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), Ct);
    }

    private static Task<Guid> ConversationOfAsync(Corfedo.Data.Context.CorfedoDbContext db, Guid run) =>
        db.IntegrationDeliveries.Where(x => x.RunId == run).Select(x => x.ConversationId).SingleAsync(Ct);
}
