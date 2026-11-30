using Corfedo.Contracts.Ai;
using Corfedo.Runtime.Execution;

namespace Corfedo.Ai.Tests.Journal;

/// <summary>A run watch through AI API's server-streaming gRPC method, as a Web process in another process reaches it.</summary>
[Trait("Category", "Integration")]
public sealed class RemoteWatchAgentRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_remote_watch_streams_the_snapshot_and_the_run_s_events_until_cancellation_ends_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var roles = new HostedOwners(AiTestData.Roles);
        await using var transport = await Corfedo.Testing.Hosting.Transport.AccessTransport.StartAsync(fixture,
            TestOperations.Gateway, profile: AccessTestHost.GatewayAndAiApi);
        var remote = transport.Remote;
        var started = await remote.InvokeAsync(new StartAgentRunRequest { ClientMessageId = Guid.NewGuid(), Text = "Where?", ProfileId = seeded.Profile },
            fixture.Authority, Ct);
        var run = started.RunId!.Value;

        await using var watch = remote.StreamAsync(new WatchAgentRunRequest { RunId = run }, fixture.Authority, Ct).GetAsyncEnumerator(Ct);
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal((AiRunStatus.Queued, 1), (watch.Current.Snapshot!.Status, watch.Current.Snapshot.ThroughSequence));
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal((WatchAgentRunItemKind.SnapshotEnd, 1L), (watch.Current.Kind, watch.Current.ThroughSequence));

        Assert.Equal(CancelAgentRunOutcome.Cancelled, (await remote.InvokeAsync(new CancelAgentRunRequest { RunId = run }, fixture.Authority, Ct)).Outcome);
        List<AgentRunEvent> events = [];
        while (await watch.MoveNextAsync())
            if (watch.Current.Event is { } item) events.Add(item);
        Assert.Equal((2L, "run_completed"), (events[0].Sequence, events[^1].Kind));
        Assert.Contains("\"outcome\":\"cancelled\"", events[^1].Payload, StringComparison.Ordinal);
    }
}
