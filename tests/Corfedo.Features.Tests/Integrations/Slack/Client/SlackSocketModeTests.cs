using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Testing.Slack;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

// The fake's Socket Mode protocol, driven with a plain ClientWebSocket.
[Trait("Category", "Integration")]
public sealed class SlackSocketModeTests
{
    [Fact]
    public async Task Connection_receives_hello_and_envelopes_and_unacknowledged_envelopes_are_redelivered()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddAppToken("xapp-one", "A1");
        slack.SocketMode.RedeliveryTimeout = TimeSpan.FromMilliseconds(200);
        using var http = new HttpClient(slack.CreateHttpHandler());
        var url = await OpenAsync(http, "xapp-one");
        Assert.StartsWith($"wss://{slack.Address.Authority}/link/?ticket=", url);
        using var socket = await ConnectAsync(slack, url);

        var hello = await ReceiveAsync(socket);
        Assert.Equal(("hello", "A1", 1), ((string)hello["type"]!, (string)hello["connection_info"]!["app_id"]!, (int)hello["num_connections"]!));
        Assert.Equal(3600, (int)hello["debug_info"]!["approximate_connection_time"]!);

        var callback = SlackPayloads.EventCallback("A1", "T1", "Ev1", SlackPayloads.AppMention("C1", "U1", "<@UBOT> hi", "1.1"));
        var first = await slack.SocketMode.SendAsync("A1", SlackSocketMode.EventsApi, callback);
        var envelope = await ReceiveAsync(socket);
        Assert.Equal((first, "events_api", false, "Ev1"), ((string)envelope["envelope_id"]!, (string)envelope["type"]!,
            (bool)envelope["accepts_response_payload"]!, (string)envelope["payload"]!["event_id"]!));
        Assert.Null(envelope["retry_attempt"]);

        // Not acknowledged: the same envelope arrives again with its retry attempt.
        var retried = await ReceiveAsync(socket);
        Assert.Equal((first, 1, "timeout"), ((string)retried["envelope_id"]!, (int)retried["retry_attempt"]!, (string)retried["retry_reason"]!));
        await SendAsync(socket, new JsonObject { ["envelope_id"] = first });

        var command = await slack.SocketMode.SendAsync("A1", SlackSocketMode.SlashCommands,
            SlackPayloads.SlashCommand("A1", "T1", "C1", "U1", "/corfedo", "help", "trigger-1"), acceptsResponsePayload: true);
        Assert.Equal(command, (string)(await ReceiveAsync(socket))["envelope_id"]!);
        await SendAsync(socket, new JsonObject { ["envelope_id"] = command, ["payload"] = new JsonObject { ["text"] = "Working on it" } });

        await slack.WaitUntilAsync(() => slack.SocketMode.Acknowledgements.Count == 2);
        Assert.Equal([(first, null), (command, "Working on it")], slack.SocketMode.Acknowledgements.Select(ack => (ack.EnvelopeId, (string?)ack.Payload?["text"])));
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.Equal([0, 1, 0], slack.SocketMode.Envelopes.Select(sent => sent.RetryAttempt));
    }

    [Fact]
    public async Task Connections_are_capped_per_app_and_can_be_refused_and_tickets_are_single_use()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddAppToken("xapp-one", "A1"); slack.AddAppToken("xapp-two", "A2");
        slack.SocketMode.ConnectionLimit = 2;
        using var http = new HttpClient(slack.CreateHttpHandler());
        var sockets = new List<ClientWebSocket>();
        try
        {
            var url = await OpenAsync(http, "xapp-one");
            sockets.Add(await ConnectAsync(slack, url));
            await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(slack, url));
            sockets.Add(await ConnectAsync(slack, await OpenAsync(http, "xapp-one")));
            await Assert.ThrowsAsync<WebSocketException>(async () => await ConnectAsync(slack, await OpenAsync(http, "xapp-one")));
            sockets.Add(await ConnectAsync(slack, await OpenAsync(http, "xapp-two")));

            slack.SocketMode.RefuseNextConnections();
            await Assert.ThrowsAsync<WebSocketException>(async () => await ConnectAsync(slack, await OpenAsync(http, "xapp-two")));
            sockets.Add(await ConnectAsync(slack, await OpenAsync(http, "xapp-two")));

            await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 4);
            Assert.Equal(2, slack.SocketMode.RefusedConnections);
            Assert.Equal(["A1", "A1", "A2", "A2"], slack.SocketMode.Connections.Select(connection => connection.AppId).Order());
        }
        finally { foreach (var socket in sockets) socket.Dispose(); }
    }

    [Fact]
    public async Task Disconnect_is_sent_before_closing_and_a_dropped_connection_is_released()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddAppToken("xapp-one", "A1");
        using var http = new HttpClient(slack.CreateHttpHandler());
        // The fake registers a connection before its hello, so reading the first hello before connecting again orders Connections.
        using var refreshed = await ConnectAsync(slack, await OpenAsync(http, "xapp-one"));
        await ReceiveAsync(refreshed);
        using var dropped = await ConnectAsync(slack, await OpenAsync(http, "xapp-one"));
        await ReceiveAsync(dropped);
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 2);
        var (first, second) = (slack.SocketMode.Connections[0], slack.SocketMode.Connections[1]);

        await slack.SocketMode.DisconnectAsync(first, "refresh_requested");
        var disconnect = await ReceiveAsync(refreshed);
        Assert.Equal(("disconnect", "refresh_requested"), ((string)disconnect["type"]!, (string)disconnect["reason"]!));
        var closing = await refreshed.ReceiveAsync(new byte[16], TestContext.Current.CancellationToken);
        Assert.Equal(WebSocketMessageType.Close, closing.MessageType);
        await refreshed.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, TestContext.Current.CancellationToken);

        slack.SocketMode.Drop(second);
        await Assert.ThrowsAnyAsync<Exception>(async () => await dropped.ReceiveAsync(new byte[16], TestContext.Current.CancellationToken));
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => slack.SocketMode.SendAsync("A1", SlackSocketMode.EventsApi, new JsonObject()));
    }

    private static async Task<string> OpenAsync(HttpClient http, string appToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://slack.com/api/apps.connections.open");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", appToken);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        var result = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        return (string)result["url"]!;
    }

    private static async Task<ClientWebSocket> ConnectAsync(SlackFake slack, string url)
    {
        var socket = new ClientWebSocket { Options = { RemoteCertificateValidationCallback = slack.CertificateValidation } };
        try { await socket.ConnectAsync(new Uri(url), TestContext.Current.CancellationToken); return socket; }
        catch { socket.Dispose(); throw; }
    }

    private static async Task<JsonObject> ReceiveAsync(ClientWebSocket socket)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var buffer = new byte[64 * 1024];
        var result = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.True(result.EndOfMessage);
        return JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count))!.AsObject();
    }

    private static Task SendAsync(ClientWebSocket socket, JsonObject message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
}
