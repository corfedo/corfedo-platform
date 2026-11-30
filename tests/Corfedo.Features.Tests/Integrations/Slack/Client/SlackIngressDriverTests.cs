using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Corfedo.Testing.Slack;
using Corfedo.Testing.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

// Signed HTTP ingress as Slack sends it, received by a loopback request URL.
[Trait("Category", "Integration")]
public sealed class SlackIngressDriverTests
{
    private const string Secret = "8f742231b10e8888abcd99yyyzzz85a5";

    // The worked example in https://docs.slack.dev/authentication/verifying-requests-from-slack#validating-a-request.
    [Fact]
    public void Signature_matches_the_documented_example()
    {
        const string body = "token=xyzz0WbapA4vBCDEFasx0q6G&team_id=T1DC2JH3J&team_domain=testteamnow&channel_id=G8PSS9T3V&channel_name=foobar&user_id=U2CERLKJA&user_name=roadrunner&command=%2Fwebhook-collect&text=&response_url=https%3A%2F%2Fhooks.slack.com%2Fcommands%2FT1DC2JH3J%2F397700885554%2F96rGlfmibIGlgcZRskXaIFfN&trigger_id=398738663015.47445629121.803a0bc887a14d10d2c447fce8b6703c";
        Assert.Equal("v0=a2114d57b48eac39b9ad189dd8316235a7b4a8d21a10bd27519666489c69b503", SlackIngressDriver.Sign(Secret, "1531420618", body));
    }

    [Fact]
    public async Task Events_are_signed_and_retried_with_the_retry_headers()
    {
        var received = new ConcurrentQueue<Received>(); var statuses = new ConcurrentQueue<int>([500, 503]);
        using var certificates = new TestCertificates();
        await using var receiver = await Receiver(certificates, received, async context =>
        {
            if (statuses.TryDequeue(out var status)) context.Response.StatusCode = status;
            else await context.Response.WriteAsync("ok");
        });
        using var http = new HttpClient(certificates.HttpHandler());
        var driver = new SlackIngressDriver(http, Secret);
        var body = SlackPayloads.EventCallback("A1", "T1", "Ev1", SlackPayloads.MessageIm("D1", "U1", "hello", "1.1"));

        var delivery = await driver.SendEventAsync(new Uri(receiver.Address, "slack/events/app-1"), body, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([(0, null, 500), (1, "http_error", 503), (2, "http_error", 200)], delivery.Attempts.Select(a => (a.RetryNum, a.RetryReason, a.StatusCode)));
        Assert.Equal([null, "1", "2"], received.Select(r => r.RetryNum));
        Assert.Equal([null, "http_error", "http_error"], received.Select(r => r.RetryReason));
        Assert.All(received, request =>
        {
            Assert.Equal(SlackIngressDriver.Sign(Secret, request.Timestamp, request.Body), request.Signature);
            Assert.InRange(long.Parse(request.Timestamp), DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Assert.Equal("application/json", request.ContentType);
            Assert.Equal("/slack/events/app-1", request.Path);
        });
        var callback = JsonNode.Parse(received.First().Body)!;
        Assert.Equal(("event_callback", "A1", "T1", "Ev1", "im"), ((string)callback["type"]!, (string)callback["api_app_id"]!, (string)callback["team_id"]!,
            (string)callback["event_id"]!, (string)callback["event"]!["channel_type"]!));
    }

    [Fact]
    public async Task Retries_follow_timeouts_and_stop_on_no_retry()
    {
        var received = new ConcurrentQueue<Received>(); var calls = 0;
        using var certificates = new TestCertificates();
        await using var receiver = await Receiver(certificates, received, async context =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1: await Task.Delay(TimeSpan.FromSeconds(2), context.RequestAborted); break;
                case 2: context.Response.StatusCode = 500; context.Response.Headers["x-slack-no-retry"] = "1"; break;
            }
        });
        using var http = new HttpClient(certificates.HttpHandler());
        var driver = new SlackIngressDriver(http, Secret) { ResponseTimeout = TimeSpan.FromMilliseconds(300) };

        var delivery = await driver.SendEventAsync(new Uri(receiver.Address, "events"), SlackPayloads.EventCallback("A1", "T1", "Ev2", SlackPayloads.AppUninstalled()),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([(0, null, (int?)null), (1, "http_timeout", 500)], delivery.Attempts.Select(a => (a.RetryNum, a.RetryReason, a.StatusCode)));
    }

    [Fact]
    public async Task Interactions_and_commands_are_form_encoded_and_can_be_skewed_corrupted_or_retargeted()
    {
        var received = new ConcurrentQueue<Received>();
        using var certificates = new TestCertificates();
        await using var receiver = await Receiver(certificates, received, context => context.Response.WriteAsync("", context.RequestAborted));
        using var http = new HttpClient(certificates.HttpHandler());
        var driver = new SlackIngressDriver(http, Secret);
        var url = new Uri(receiver.Address, "interactions");
        var cancel = TestContext.Current.CancellationToken;

        await driver.SendInteractionAsync(url, SlackPayloads.BlockActions("A1", "T1", "U1", "trigger-1", "D1", "2.2", "1.1", "feedback_good", "run-1"),
            new SlackSigning(TimestampSkew: TimeSpan.FromMinutes(-10)), cancel);
        await driver.SendSlashCommandAsync(url, SlackPayloads.SlashCommand("A1", "T1", "C1", "U1", "/corfedo", "find the parser", "trigger-2"),
            new SlackSigning(CorruptSignature: true, ApiAppId: "A9"), cancel);
        // Signed with another secret, as by an app whose secret Corfedo does not hold.
        await driver.SendEventAsync(url, SlackPayloads.UrlVerification("challenge-1"), new SlackSigning(SigningSecret: "other"), cancel);

        var (interaction, command, verification) = (received.ElementAt(0), received.ElementAt(1), received.ElementAt(2));
        Assert.Equal("application/x-www-form-urlencoded", interaction.ContentType);
        var payload = JsonNode.Parse(QueryHelpers.ParseQuery(interaction.Body)["payload"].ToString())!;
        Assert.Equal(("block_actions", "trigger-1", "A1", "feedback_good", "1.1"),
            ((string)payload["type"]!, (string)payload["trigger_id"]!, (string)payload["api_app_id"]!, (string)payload["actions"]![0]!["action_id"]!, (string)payload["container"]!["thread_ts"]!));
        Assert.Equal(SlackIngressDriver.Sign(Secret, interaction.Timestamp, interaction.Body), interaction.Signature);
        Assert.InRange(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - long.Parse(interaction.Timestamp), 599, 601);

        var fields = QueryHelpers.ParseQuery(command.Body);
        Assert.Equal(("/corfedo", "find the parser", "A9", "trigger-2"), (fields["command"].ToString(), fields["text"].ToString(), fields["api_app_id"].ToString(), fields["trigger_id"].ToString()));
        Assert.NotEqual(SlackIngressDriver.Sign(Secret, command.Timestamp, command.Body), command.Signature);
        Assert.Equal(SlackIngressDriver.Sign("other", verification.Timestamp, verification.Body), verification.Signature);
        Assert.Equal("challenge-1", (string)JsonNode.Parse(verification.Body)!["challenge"]!);
    }

    private static Task<HttpsTestServer> Receiver(TestCertificates certificates, ConcurrentQueue<Received> received, Func<HttpContext, Task> respond) =>
        HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            var headers = context.Request.Headers;
            received.Enqueue(new Received(context.Request.Path, context.Request.ContentType?.Split(';')[0], body, headers["X-Slack-Request-Timestamp"].ToString(),
                headers["X-Slack-Signature"].ToString(), headers["X-Slack-Retry-Num"].FirstOrDefault(), headers["X-Slack-Retry-Reason"].FirstOrDefault()));
            await respond(context);
        }));

    private sealed record Received(string Path, string? ContentType, string Body, string Timestamp, string Signature, string? RetryNum, string? RetryReason);
}
