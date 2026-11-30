using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Testing.Slack;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

// Corfedo's Socket Mode client against the fake: hello, envelopes as Slack sent them, acknowledgement only on request, stop.
[Trait("Category", "Integration")]
public sealed class SlackSocketClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_connection_reports_its_app_and_envelopes_and_acknowledges_only_when_asked()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddAppToken("xapp-one", "A1");
        using var http = new HttpClient(slack.CreateHttpHandler());
        var client = new SlackSocketConnector(http, new SlackWebSockets { CertificateValidation = slack.CertificateValidation }).Client("xapp-one");

        await client.ConnectAsync(Ct);
        Assert.Equal("A1", Assert.IsType<SlackSocketHello>(await NextAsync(client)).AppId);
        Assert.Equal("xapp-one", Assert.Single(slack.CallsTo("apps.connections.open")).Token);
        var sent = await slack.SocketMode.SendAsync("A1", SlackSocketMode.EventsApi,
            SlackPayloads.EventCallback("A1", "T1", "Ev1", SlackPayloads.AppMention("C1", "U1", "<@UBOT> where is the parser?", "1.1")));

        var envelope = Assert.IsType<SlackEnvelope>(await NextAsync(client));
        Assert.Equal((sent, SlackSocketMode.EventsApi, "Ev1"), (envelope.EnvelopeId, envelope.Type, (string?)envelope.Payload["event_id"]));
        Assert.Empty(slack.SocketMode.Acknowledgements);
        await client.AcknowledgeAsync(envelope);
        await slack.WaitUntilAsync(() => slack.SocketMode.Acknowledgements.Count == 1);
        Assert.Equal(sent, slack.SocketMode.Acknowledgements[0].EnvelopeId);

        await client.DisposeAsync();
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 0);
        Assert.False(client.Connected);
    }

    [Fact]
    public async Task A_refused_app_level_token_fails_the_connection_with_slacks_error()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddAppToken("xapp-one", "A1");
        slack.RevokeToken("xapp-one");
        using var http = new HttpClient(slack.CreateHttpHandler());
        await using var client = new SlackSocketConnector(http, new SlackWebSockets { CertificateValidation = slack.CertificateValidation }).Client("xapp-one");

        var failure = await Assert.ThrowsAsync<SlackCallFailure>(() => client.ConnectAsync(Ct));
        Assert.Equal("token_revoked", failure.ErrorCode);
        Assert.Empty(slack.SocketMode.Connections);
    }

    private static async Task<SlackSocketMessage> NextAsync(SlackSocketClient client)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return await client.Messages.ReadAsync(timeout.Token);
    }
}
