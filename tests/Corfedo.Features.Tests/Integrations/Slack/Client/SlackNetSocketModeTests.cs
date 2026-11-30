using System.Threading.Channels;
using Corfedo.Testing.Slack;
using SlackNet;
using SlackNet.Events;
using SlackNet.SocketMode;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

// SlackNet 0.19.0's CoreSocketModeClient against the fake: acknowledgement stays with the caller; reconnection behaviour.
[Trait("Category", "Integration")]
public sealed class SlackNetSocketModeTests
{
    [Fact]
    public async Task Envelopes_are_acknowledged_only_when_the_caller_sends_the_acknowledgement()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddAppToken("xapp-one", "A1");
        slack.SocketMode.RedeliveryTimeout = TimeSpan.FromMilliseconds(500);
        using var http = new HttpClient(slack.CreateHttpHandler());
        await using var client = Client(slack, http);
        var messages = Messages(client, out var subscription);
        using var _ = subscription;

        await client.Connect(new SocketModeConnectionOptions { NumberOfConnections = 1 }, TestContext.Current.CancellationToken);
        var hello = await Next<SlackNet.SocketMode.Hello>(messages);
        Assert.Equal(("A1", 1), (hello.ConnectionInfo.AppId, hello.NumConnections));

        var mention = await slack.SocketMode.SendAsync("A1", SlackSocketMode.EventsApi,
            SlackPayloads.EventCallback("A1", "T1", "Ev1", SlackPayloads.AppMention("C1", "U1", "<@UBOT> where is the parser?", "1.1")));
        var action = await slack.SocketMode.SendAsync("A1", SlackSocketMode.Interactive,
            SlackPayloads.BlockActions("A1", "T1", "U1", "trigger-1", "D1", "2.2", "1.1", "feedback_good", "run-1"));

        // The event's handler fails, so nothing is sent for it; the interaction is acknowledged.
        var @event = await Next<EventEnvelope>(messages);
        Assert.Equal((mention, "Ev1", "<@UBOT> where is the parser?"), (@event.EnvelopeId, @event.Payload.EventId, Assert.IsType<AppMention>(@event.Payload.Event).Text));
        var interaction = await Next<InteractionEnvelope>(messages);
        Assert.Equal(action, interaction.EnvelopeId);
        await client.Send(interaction.SocketId, new Acknowledgement { EnvelopeId = interaction.EnvelopeId });
        await slack.WaitUntilAsync(() => slack.SocketMode.Acknowledgements.Count == 1);
        Assert.Equal(action, slack.SocketMode.Acknowledgements[0].EnvelopeId);

        var redelivered = await Next<EventEnvelope>(messages);
        Assert.Equal((mention, 1, "timeout"), (redelivered.EnvelopeId, redelivered.RetryAttempt, redelivered.RetryReason));
        await client.Send(redelivered.SocketId, new Acknowledgement<object> { EnvelopeId = redelivered.EnvelopeId, Payload = new { text = "ok" } });
        await slack.WaitUntilAsync(() => slack.SocketMode.Acknowledgements.Count == 2);
        Assert.Equal("ok", (string?)slack.SocketMode.Acknowledgements[1].Payload?["text"]);
        Assert.Empty(slack.CallsTo("chat.postMessage"));
    }

    [Fact]
    public async Task Client_reconnects_after_refresh_and_after_a_dropped_socket()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddAppToken("xapp-one", "A1");
        using var http = new HttpClient(slack.CreateHttpHandler());
        await using var client = Client(slack, http);
        var messages = Messages(client, out var subscription);
        using var _ = subscription;
        var raw = new List<string>();
        using var rawSubscription = client.RawSocketMessages.Subscribe(message => { lock (raw) raw.Add(message.Message); });

        await client.Connect(new SocketModeConnectionOptions { NumberOfConnections = 1 }, TestContext.Current.CancellationToken);
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 1);

        // The fake lists a closed connection until its receive loop ends, which can be after the client has already called
        // apps.connections.open again, so each step waits for the replacement connection rather than a connection count.
        var first = slack.SocketMode.Connections[0];
        await slack.SocketMode.DisconnectAsync(first, "refresh_requested");
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections is [var next] && next.Id != first.Id);
        Assert.Equal(2, slack.CallsTo("apps.connections.open").Count);
        Assert.Equal(DisconnectReason.RefreshRequested, (await Next<Disconnect>(messages)).Reason);

        var second = slack.SocketMode.Connections[0];
        slack.SocketMode.Drop(second);
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections is [var next] && next.Id != second.Id);
        Assert.Equal(3, slack.CallsTo("apps.connections.open").Count);
        Assert.True(client.Connected);

        // The documented "warning" and "link_disabled" reasons are outside SlackNet's DisconnectReason, so those messages
        // reach RawSocketMessages but not Messages; the connection stays open until Slack closes it.
        await slack.SocketMode.DisconnectAsync(slack.SocketMode.Connections[0], "warning", close: false);
        await slack.SocketMode.DisconnectAsync(slack.SocketMode.Connections[0], "link_disabled", close: false);
        var envelope = await slack.SocketMode.SendAsync("A1", SlackSocketMode.EventsApi, SlackPayloads.EventCallback("A1", "T1", "Ev2", SlackPayloads.AppUninstalled()));
        Assert.Equal(envelope, (await Next<EventEnvelope>(messages)).EnvelopeId);
        lock (raw) Assert.Equal(2, raw.Count(message => message.Contains("\"warning\"") || message.Contains("\"link_disabled\"")));
        Assert.True(client.Connected);
    }

    [Fact]
    public async Task Refused_connection_is_retried_but_a_slack_error_on_reconnect_ends_the_client()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddAppToken("xapp-one", "A1");
        using var http = new HttpClient(slack.CreateHttpHandler());
        await using var client = Client(slack, http);

        // A refused handshake is a transport failure: SlackNet retries after its 1 s backoff.
        slack.SocketMode.RefuseNextConnections();
        await client.Connect(new SocketModeConnectionOptions { NumberOfConnections = 1 }, TestContext.Current.CancellationToken);
        Assert.Equal((1, 2, 1), (slack.SocketMode.RefusedConnections, slack.CallsTo("apps.connections.open").Count, slack.SocketMode.Connections.Count));

        // A Slack error from apps.connections.open while reconnecting stops the client: it is not retried or reported.
        slack.Inject("apps.connections.open", SlackFault.Error("internal_error"));
        slack.SocketMode.Drop(slack.SocketMode.Connections[0]);
        await slack.WaitUntilAsync(() => slack.CallsTo("apps.connections.open").Count == 3 && slack.SocketMode.Connections.Count == 0);
        await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
        Assert.Equal((3, 0, false), (slack.CallsTo("apps.connections.open").Count, slack.SocketMode.Connections.Count, client.Connected));

        // An error on the first connection surfaces from Connect.
        await using var second = Client(slack, http);
        slack.Inject("apps.connections.open", SlackFault.Error("invalid_auth"));
        Assert.Equal("invalid_auth", (await Assert.ThrowsAsync<SlackException>(() => second.Connect(new SocketModeConnectionOptions { NumberOfConnections = 1 }, TestContext.Current.CancellationToken))).ErrorCode);
    }

    private static CoreSocketModeClient Client(SlackFake slack, HttpClient http) =>
        new(SlackNetFixture.Client(http, () => "xoxb-unused", () => "xapp-one"), new SlackNetFixture.WebSockets(slack), SlackNetFixture.Json, Default.Scheduler, Default.Logger);

    private static ChannelReader<SocketMessage> Messages(CoreSocketModeClient client, out IDisposable subscription)
    {
        var channel = System.Threading.Channels.Channel.CreateUnbounded<SocketMessage>();
        subscription = client.Messages.Subscribe(message => channel.Writer.TryWrite(message));
        return channel.Reader;
    }

    private static async Task<T> Next<T>(ChannelReader<SocketMessage> messages) where T : SocketMessage
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
            if (await messages.ReadAsync(timeout.Token) is T message) return message;
    }
}
