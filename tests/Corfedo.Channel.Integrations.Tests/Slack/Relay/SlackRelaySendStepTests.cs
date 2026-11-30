using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Channel.Integrations.Slack.Relay;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Slack;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;
using static Corfedo.Channel.Integrations.Tests.Slack.Relay.SlackRelayTests;
using static Corfedo.Channel.Integrations.Tests.Slack.SlackSendStepTests;

namespace Corfedo.Channel.Integrations.Tests.Slack.Relay;

/// <summary>
/// The Slack relay's at-most-once messages (<see cref="SendSteps"/>): a delivery whose holder told the thread that the answer could not be
/// delivered, or that it was withdrawn, and stopped before the delivery's end was recorded is taken over without a second message. The
/// integrations process runs without the relay, so each holder claims the delivery's lease and runs the delivery as the relay does.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SlackRelaySendStepTests
{
    private const string Post = "chat.postMessage", SetStatus = "agents.sessions.setStatus";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_failed_delivery_taken_over_before_its_end_was_recorded_tells_its_thread_once_that_the_answer_was_not_delivered()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));

        // Slack refuses the holder's first call, which fails the delivery at once.
        slack.Inject(SetStatus, SlackFault.Error("channel_not_found"));
        await InterruptedAsync(fixture, host, slack, run);
        Assert.Equal([SlackRelayDelivery.Undelivered], slack.Messages.Select(Markdown));
        Assert.Equal((IntegrationDeliveryState.Open, 0, (string?)null), await StateAsync(fixture));

        slack.Inject(SetStatus, SlackFault.Error("channel_not_found"));
        await TakenOverAsync(fixture, host, run);

        Assert.Equal((IntegrationDeliveryState.Failed, 1, "channel_not_found"), await StateAsync(fixture));
        Assert.Equal([SlackRelayDelivery.Undelivered], slack.Messages.Select(Markdown));
        Assert.Single(slack.CallsTo(Post));
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);
        Assert.Equal([(run, SendSteps.Undelivered)], await SendClaimsAsync(fixture));
    }

    [Fact]
    public async Task A_withdrawn_delivery_taken_over_before_its_end_was_recorded_posts_the_note_after_its_stopped_stream_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        await StoppedStreamAsync(fixture, host, installation);
        Guid conversation;
        await using (var db = fixture.TenantDb()) conversation = (await db.IntegrationDeliveries.SingleAsync(Ct)).ConversationId;
        // The delivery is withdrawn as the deletion of its conversation withdraws it.
        Assert.Equal(1, await host.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(
            new WithdrawConversationDeliveries { TenantId = fixture.Tenant, ConversationId = conversation }, Ct));

        await InterruptedAsync(fixture, host, slack, run);
        Assert.Equal([("1.0", SlackRelayDelivery.DeletedNote)], slack.Messages.Select(x => (x.ThreadTs, Markdown(x))));
        Assert.Equal((IntegrationDeliveryState.Open, 0, (string?)null), await StateAsync(fixture));

        await TakenOverAsync(fixture, host, run);

        Assert.Equal((IntegrationDeliveryState.Withdrawn, 0, (string?)null), await StateAsync(fixture));
        Assert.Equal([SlackRelayDelivery.DeletedNote], slack.Messages.Select(Markdown));
        Assert.Single(slack.CallsTo(Post));
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);
        Assert.Equal([(run, SendSteps.Withdrawn)], await SendClaimsAsync(fixture));
    }

    // The delivery's first holder runs it until Slack holds the status that follows its message to the thread, and stops there as a relay that
    // shuts down or learns that its lease is lost does: the delivery's end is not recorded.
    private static async Task InterruptedAsync(IdentityFixture fixture, IHost host, SlackFake slack, Guid run)
    {
        slack.Inject(SetStatus, SlackFault.Delay(TimeSpan.FromSeconds(30)));
        var lease = (await host.Services.GetRequiredService<LeaseOperations>().ClaimAsync(IntegrationDeliveryLeases.Source, run, Ct, OwnerId.New()))!.Lease;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = (await DeliveryAsync(fixture, host, lease)).RunAsync(attempt.Token);
        await slack.WaitUntilAsync(() => running.IsCompleted || slack.CallsTo(SetStatus).Any(x => x.Argument("status") == "active"));
        await attempt.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    // Another relay takes the open delivery over once its holder's lease expired, and runs it to its end.
    private static async Task TakenOverAsync(IdentityFixture fixture, IHost host, Guid run)
    {
        await ExpireDeliveryAsync(host, run);
        var lease = (await host.Services.GetRequiredService<LeaseOperations>().ClaimAsync(IntegrationDeliveryLeases.Source, run, Ct, OwnerId.New()))!.Lease;
        Assert.Equal(2L, lease.Epoch);
        await (await DeliveryAsync(fixture, host, lease)).RunAsync(Ct);
    }

    // The delivery of the lease's run as the relay's handler creates it for the lease's holder.
    private static async Task<SlackRelayDelivery> DeliveryAsync(IdentityFixture fixture, IHost host, Lease<Guid> lease)
    {
        var services = host.Services;
        var invoker = services.GetRequiredService<OperationInvoker>();
        var record = await invoker.InvokeSystemAsync(new ReadDelivery { TenantId = fixture.Tenant, RunId = lease.Key }, Ct);
        return new(lease, record, RelayPolicy, new SlackRelayOptions(), services.GetRequiredService<SlackWebApi>(),
            services.GetRequiredService<IIntegrationAgentRuns>(), invoker, services.GetRequiredService<SnapshotStore<Guid, IntegrationCredential>>(),
            services.GetRequiredService<HostingOptions>(), services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<SlackRelayDelivery>>());
    }

    // An earlier holder streamed the start of the answer and stopped the stream with the session still processing, to post the answer below it.
    private static async Task StoppedStreamAsync(IdentityFixture fixture, IHost host, IntegrationInstallation installation)
    {
        var web = host.Services.GetRequiredService<SlackWebApi>();
        await web.SetSessionStatusAsync(Token, "D0ADA", "1.0", SlackSessionStatus.Processing, "Where is the index built?", "U0ADA", Ct);
        var ts = await web.StartStreamAsync(Token, "D0ADA", "1.0", "U0ADA", installation.ExternalWorkspaceId, new() { Markdown = "The index" }, Ct);
        await web.StopStreamAsync(Token, "D0ADA", ts, new(), SlackSessionStatus.Processing, Ct);
        await using var db = fixture.TenantDb();
        var delivery = await db.SlackDeliveries.SingleAsync(Ct);
        (delivery.State, delivery.StreamTimestamp, delivery.StreamStartedAt, delivery.SessionStatus, delivery.SessionStatusAt, delivery.Title) =
            (SlackDeliveryState.Stopped, ts, DateTimeOffset.UtcNow, SlackSessionState.Processing, DateTimeOffset.UtcNow, null);
        await db.SaveChangesAsync(Ct);
    }

    // The state of the test's delivery, its recorded failed attempts and the code of the last one.
    private static async Task<(IntegrationDeliveryState State, int Attempts, string? LastErrorCode)> StateAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        var delivery = await db.IntegrationDeliveries.AsNoTracking().SingleAsync(Ct);
        return (delivery.State, delivery.Attempts, delivery.LastErrorCode);
    }
}
