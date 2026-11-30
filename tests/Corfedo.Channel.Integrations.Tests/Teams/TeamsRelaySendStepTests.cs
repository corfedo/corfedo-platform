using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Channel.Integrations.Teams.Credentials;
using Corfedo.Channel.Integrations.Teams.Relay;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Teams;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;
using static Corfedo.Channel.Integrations.Tests.Teams.TeamsRelayTests;

namespace Corfedo.Channel.Integrations.Tests.Teams;

/// <summary>
/// The Teams relay's at-most-once telling that an answer could not be delivered (<see cref="SendSteps"/>): a failed delivery whose holder
/// told the conversation, by a message or by the end of its stream, and stopped before the delivery's end was recorded is taken over without
/// a second telling. The integrations process runs without the relay, so each holder claims the delivery's lease and runs the delivery as the
/// relay does.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TeamsRelaySendStepTests
{
    private const string Send = TeamsOperations.SendActivity;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A refusal that fails a delivery at once when Teams answers every way of sending with it.
    private static readonly TeamsFault Refused = TeamsFault.Error(400, "BadArgument", "Invalid activity.");
    // Teams holds the request this long before it takes it, in which time the request's holder is stopped.
    private static readonly TeamsFault Held = TeamsFault.Delay(TimeSpan.FromSeconds(2));

    [Fact]
    public async Task A_failed_delivery_without_a_stream_taken_over_before_its_end_was_recorded_tells_its_conversation_once_in_a_message()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, host, setup, setup.Activities.PersonalMessage(chat, alex, "Where is the index built?"));

        // Teams refuses the holder's stream and the progress message that would continue below it, which fails the delivery at once.
        teams.Inject(Send, Refused, 2);
        teams.Inject(Send, Held);
        await InterruptedAsync(fixture, host, teams, run);
        Assert.Equal([TeamsRelayDelivery.Undelivered], teams.Activities(chat.Id).Select(x => x.Text));
        Assert.Equal((IntegrationDeliveryState.Open, 0, (string?)null), await StateAsync(fixture));

        teams.Inject(Send, Refused, 2);
        await TakenOverAsync(fixture, host, run);

        Assert.Equal((IntegrationDeliveryState.Failed, 1, "BadArgument"), await StateAsync(fixture));
        Assert.Equal([TeamsRelayDelivery.Undelivered], teams.Activities(chat.Id).Select(x => x.Text));
        Assert.Single(teams.CallsTo(Send), ToldUndelivered);
        Assert.Empty(teams.Streams);
        Assert.Equal([(run, SendSteps.Undelivered)], await setup.SendClaimsAsync());
    }

    [Fact]
    public async Task A_failed_delivery_with_an_open_stream_taken_over_before_its_end_was_recorded_ends_the_stream_once_with_the_text_and_posts_no_message()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, host, setup, setup.Activities.PersonalMessage(chat, alex, "Where is the index built?"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index is built" });

        await InterruptedAsync(fixture, host, teams, run, async () =>
        {
            await teams.WaitUntilAsync(() => teams.Streams.Count == 1);
            // Teams refuses the answer as the stream's final message and as a message, each with its entities and without them, which fails
            // the delivery at once with its stream open.
            teams.Inject(Send, Refused, 4);
            teams.Inject(Send, Held);
            await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        });
        var stream = Assert.Single(teams.Streams);
        Assert.Equal((TeamsStreamState.Final, TeamsRelayDelivery.Undelivered), (stream.State, (string?)stream.Final!["text"]));
        Assert.Equal((IntegrationDeliveryState.Open, 0, (string?)null), await StateAsync(fixture));

        teams.Inject(Send, Refused, 4);
        await TakenOverAsync(fixture, host, run);

        Assert.Equal((IntegrationDeliveryState.Failed, 1, "BadArgument"), await StateAsync(fixture));
        Assert.Equal(TeamsRelayDelivery.Undelivered, (string?)Assert.Single(teams.Streams).Final!["text"]);
        // The stream's final message is all the conversation shows, and no other request carried the text.
        Assert.Equal([stream.Id], teams.Activities(chat.Id).Select(x => x.Id));
        Assert.Single(teams.CallsTo(Send), ToldUndelivered);
        Assert.Equal([(run, SendSteps.Undelivered)], await setup.SendClaimsAsync());
    }

    // The integrations process without the relay; the AI API's journal is read every 50 ms.
    private static Task<IntegrationHosts> StartAsync(IdentityFixture fixture, TeamsFake teams) =>
        IntegrationHosts.StartAsync(fixture, teams, ProfileHost.Values(new Corfedo.Ai.Journal.RunJournalOptions { Poll = TimeSpan.FromMilliseconds(50) }));

    // A request that tells the conversation that the answer could not be delivered: a message or a stream's final message.
    private static bool ToldUndelivered(TeamsApiCall call) => (string?)call.Json?["text"] == TeamsRelayDelivery.Undelivered;

    // The delivery's first holder runs it, through what fails it, until Teams holds the request that tells the conversation, and stops there
    // as a relay that shuts down or learns that its lease is lost does. Teams takes the request, which is not cut off, and the delivery's end
    // is not recorded.
    private static async Task InterruptedAsync(IdentityFixture fixture, IHost host, TeamsFake teams, Guid run, Func<Task>? failing = null)
    {
        var lease = (await host.Services.GetRequiredService<LeaseOperations>().ClaimAsync(DeliverySource(host), run, Ct, OwnerId.New()))!.Lease;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = (await DeliveryAsync(fixture, host, lease)).RunAsync(attempt.Token);
        if (failing is not null) await failing();
        await teams.WaitUntilAsync(() => running.IsCompleted || teams.CallsTo(Send).Any(ToldUndelivered));
        await attempt.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    // Another relay takes the open delivery over once its holder's lease expired, and runs it to its end.
    private static async Task TakenOverAsync(IdentityFixture fixture, IHost host, Guid run)
    {
        await ExpireDeliveryAsync(host, run);
        var lease = (await host.Services.GetRequiredService<LeaseOperations>().ClaimAsync(DeliverySource(host), run, Ct, OwnerId.New()))!.Lease;
        Assert.Equal(2L, lease.Epoch);
        await (await DeliveryAsync(fixture, host, lease)).RunAsync(Ct);
    }

    // The delivery of the lease's run as the Teams provider creates it for the lease's holder.
    private static async Task<TeamsRelayDelivery> DeliveryAsync(IdentityFixture fixture, IHost host, Lease<Guid> lease)
    {
        var services = host.Services;
        var invoker = services.GetRequiredService<OperationInvoker>();
        var record = await invoker.InvokeSystemAsync(new ReadDelivery { TenantId = fixture.Tenant, RunId = lease.Key }, Ct);
        return new(lease, record, RelayPolicy, Options, services.GetRequiredService<TeamsConnector>(), services.GetRequiredService<TeamsAppTokens>(),
            services.GetRequiredService<IIntegrationAgentRuns>(), invoker, services.GetRequiredService<SnapshotStore<Guid, IntegrationCredential>>(),
            services.GetRequiredService<HostingOptions>(), services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<TeamsRelayDelivery>>());
    }

    // The state of the test's delivery, its recorded failed attempts and the code of the last one.
    private static async Task<(IntegrationDeliveryState State, int Attempts, string? LastErrorCode)> StateAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        var delivery = await db.IntegrationDeliveries.AsNoTracking().SingleAsync(Ct);
        return (delivery.State, delivery.Attempts, delivery.LastErrorCode);
    }
}
