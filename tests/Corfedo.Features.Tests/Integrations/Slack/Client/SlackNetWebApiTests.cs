using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Testing.Slack;
using SlackNet;
using SlackNet.Blocks;
using SlackNet.WebApi;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

// SlackNet 0.19.0 against the fake: what it sends for the methods Corfedo needs and how failures surface.
[Trait("Category", "Integration")]
public sealed class SlackNetWebApiTests
{
    private static readonly SlackBotToken Bot = new("xoxb-one", "A1", "T1", "UBOT1", "BBOT1");

    [Fact]
    public async Task Streaming_methods_send_slacks_wire_shape()
    {
        await using var slack = await SlackFake.StartAsync(); slack.AddBotToken(Bot);
        using var http = new HttpClient(slack.CreateHttpHandler());
        var client = SlackNetFixture.Client(http, () => Bot.Token);
        var cancel = TestContext.Current.CancellationToken;

        var started = await client.Chat.StartStream("C1", "1.1", recipientUserId: "U1", recipientTeamId: "T1",
            chunks: [new MarkdownTextChunk { Text = "Looking" }, new TaskUpdateChunk { Id = "call-1", Title = "Search code", Status = TaskCardStatus.InProgress }],
            cancellationToken: cancel);
        await client.Chat.AppendStream("C1", started.Ts, chunks: [new TaskUpdateChunk { Id = "call-1", Title = "Search code", Status = TaskCardStatus.Complete, Output = "3 results" }],
            cancellationToken: cancel);
        // The same method through the generic Post, with a typed request and response.
        var appended = await client.Post<StreamTs>("chat.appendStream",
            SlackNetFixture.Args(new StreamAppend("C1", started.Ts, [new MarkdownTextChunk { Text = " done." }])), cancel);
        var stopped = await client.Chat.StopStream("C1", started.Ts, blocks: [new ContextActionsBlock()], sessionStatus: AgentSessionStatus.Active, cancellationToken: cancel);

        Assert.Equal((started.Ts, started.Ts, "Looking done."), (appended.Ts, stopped.Ts, stopped.Message.Text));
        var start = slack.CallsTo("chat.startStream").Single();
        Assert.Equal(("POST", "application/json; charset=utf-8", "xoxb-one"), (start.HttpMethod, start.ContentType, start.Token));
        Assert.Equal(("C1", "1.1", "U1", "T1"), (start.Argument("channel"), start.Argument("thread_ts"), start.Argument("recipient_user_id"), start.Argument("recipient_team_id")));
        var chunks = (JsonArray)start.Arguments["chunks"]!;
        Assert.Equal(["markdown_text", "task_update"], chunks.Select(chunk => (string)chunk!["type"]!));
        Assert.Equal("in_progress", (string)chunks[1]!["status"]!);
        Assert.Null(chunks[1]!["sources"]);
        Assert.Null(start.Arguments["markdown_text"]);
        var stop = slack.CallsTo("chat.stopStream").Single();
        Assert.Equal(("active", "context_actions"), (stop.Argument("session_status"), (string)stop.Arguments["blocks"]![0]!["type"]!));
        var stream = Assert.Single(slack.Streams);
        Assert.Equal((SlackStreamState.Stopped, 2, "complete"), (stream.State, stream.Appends, (string)stream.Chunks[2]["status"]!));
    }

    [Fact]
    public async Task Agent_session_methods_and_suggested_prompts()
    {
        await using var slack = await SlackFake.StartAsync(); slack.AddBotToken(Bot);
        using var http = new HttpClient(slack.CreateHttpHandler());
        var client = SlackNetFixture.Client(http, () => Bot.Token);
        var cancel = TestContext.Current.CancellationToken;

        var status = await client.AgentsSessions.SetStatus("D1", "1.1", AgentSessionStatus.Processing, title: "Parser question", initiatorUserId: "U1", cancellationToken: cancel);
        Assert.Equal(AgentSessionStatus.Processing, status.Status);
        Assert.Equal("processing", slack.CallsTo("agents.sessions.setStatus").Single().Argument("status"));

        await client.AgentsSessions.SetStatus("D1", "1.1", AgentSessionStatus.Active, cancellationToken: cancel);
        Assert.Equal(new SlackSession("D1", "1.1", "active", "Parser question", "U1"), slack.FindSession("D1", "1.1"));

        // The overload without thread_ts, as agent apps require.
        await client.AssistantThreads.SetSuggestedPrompts("D1", [new AssistantPrompt { Title = "Explain", Message = "Explain the indexer" }], "Try", cancel);
        var prompts = Assert.Single(slack.SuggestedPrompts);
        Assert.Equal((null, "Try", "Explain the indexer"), (prompts.ThreadTs, prompts.Title, (string?)prompts.Prompts[0]!["message"]));
    }

    [Fact]
    public async Task Errors_rate_limits_and_lost_responses_surface_distinctly()
    {
        await using var slack = await SlackFake.StartAsync(); slack.AddBotToken(Bot);
        using var http = new HttpClient(slack.CreateHttpHandler());
        var client = SlackNetFixture.Client(http, () => Bot.Token);
        var cancel = TestContext.Current.CancellationToken;

        slack.Inject("chat.postMessage", SlackFault.Error("token_revoked"));
        var error = await Assert.ThrowsAsync<SlackException>(() => client.Chat.PostMessage(new Message { Channel = "D1", Text = "a" }, cancel));
        Assert.Equal("token_revoked", error.ErrorCode);

        slack.Inject("chat.postMessage", SlackFault.RateLimited(TimeSpan.FromSeconds(7)));
        var limited = await Assert.ThrowsAsync<SlackRateLimitException>(() => client.Chat.PostMessage(new Message { Channel = "D1", Text = "a" }, cancel));
        Assert.Equal(TimeSpan.FromSeconds(7), limited.RetryAfter);

        // With SlackNet's default, a 429 is retried after Retry-After without a limit on attempts.
        var retrying = SlackNetFixture.Client(http, () => Bot.Token, retryOnRateLimit: true);
        slack.Inject("chat.postMessage", SlackFault.RateLimited(TimeSpan.FromSeconds(1)), times: 2);
        var clock = Stopwatch.StartNew();
        await retrying.Chat.PostMessage(new Message { Channel = "D1", Text = "a" }, cancel);
        // Timers count coarse whole-millisecond ticks, so the two 1 s waits can end slightly early by the stopwatch.
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(1980), $"{clock.Elapsed} for two 1 s waits");
        Assert.Equal(5, slack.CallsTo("chat.postMessage").Count);

        // A lost response is a transport exception, not a Slack error; the append was applied.
        var ts = (await client.Chat.StartStream("D1", "1.1", markdownText: "a", cancellationToken: cancel)).Ts;
        slack.Inject("chat.appendStream", SlackFault.DropResponse);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.Chat.AppendStream("D1", ts, markdownText: "b", cancellationToken: cancel));
        Assert.Equal("ab", Assert.Single(slack.Streams).Text);

        slack.Inject("chat.appendStream", SlackFault.Delay(TimeSpan.FromSeconds(5)));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Chat.AppendStream("D1", ts, markdownText: "c", cancellationToken: timeout.Token));
    }

    [Fact]
    public async Task Bot_token_is_read_at_each_call()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddBotToken(Bot); slack.AddBotToken(Bot with { Token = "xoxb-two" });
        using var http = new HttpClient(slack.CreateHttpHandler());
        var current = Bot.Token;
        var client = SlackNetFixture.Client(http, () => Volatile.Read(ref current));
        var cancel = TestContext.Current.CancellationToken;

        slack.Inject("auth.test", SlackFault.Delay(TimeSpan.FromMilliseconds(300)));
        var inFlight = client.Auth.Test(cancel);
        await slack.WaitUntilAsync(() => slack.CallsTo("auth.test").Count == 1);
        Volatile.Write(ref current, "xoxb-two");
        await client.Auth.Test(cancel);
        var identity = await inFlight;

        Assert.Equal(("T1", "UBOT1", "BBOT1"), (identity.TeamId, identity.UserId, identity.BotId));
        Assert.Equal(["xoxb-one", "xoxb-two"], slack.CallsTo("auth.test").Select(call => call.Token));
    }

    [Fact]
    public async Task Files_upload_completes_into_the_thread()
    {
        await using var slack = await SlackFake.StartAsync(); slack.AddBotToken(Bot);
        using var http = new HttpClient(slack.CreateHttpHandler());
        var client = SlackNetFixture.Client(http, () => Bot.Token);

        var file = await client.Files.Upload(new FileUpload("answer.md", "# Answer\n"u8.ToArray()) { Title = "Answer", AltText = "The answer" },
            channelId: "D1", threadTs: "1.1", cancellationToken: TestContext.Current.CancellationToken);

        var uploaded = Assert.Single(slack.Files);
        Assert.Equal((uploaded.Id, "Answer"), (file.Id, file.Title));
        Assert.Equal(("answer.md", 9, "# Answer\n", true, "D1", "1.1", "Answer"),
            (uploaded.FileName, uploaded.Length, Encoding.UTF8.GetString(uploaded.Content!), uploaded.Completed, uploaded.ChannelId, uploaded.ThreadTs, uploaded.Title));
        // files.getUploadURLExternal goes as GET with query arguments; SlackNet names the alt text alt_text, the reference alt_txt.
        var request = slack.CallsTo("files.getUploadURLExternal").Single();
        Assert.Equal(("GET", "The answer", null), (request.HttpMethod, request.Argument("alt_text"), uploaded.AltText));
    }

    [Fact]
    public async Task Install_exchange_identity_check_and_sign_in_token()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddOAuthClient(new SlackOAuthClient("A1", "client-1", "secret-1"));
        slack.AddInstallGrant(new SlackInstallGrant("code-1", "client-1", Bot, "chat:write,im:history,assistant:write", "UADMIN", "https://corfedo.test/callback"));
        using var http = new HttpClient(slack.CreateHttpHandler());
        var client = SlackNetFixture.Client(http, () => "");
        var cancel = TestContext.Current.CancellationToken;

        var installed = await client.OAuthV2.Access("client-1", "secret-1", "code-1", null, "https://corfedo.test/callback", null, cancellationToken: cancel);
        Assert.Equal(("xoxb-one", "A1", "UBOT1", "T1", "chat:write,im:history,assistant:write", false),
            (installed.AccessToken, installed.AppId, installed.BotUserId, installed.Team!.Id, installed.Scope, installed.IsEnterpriseInstall));
        Assert.Null(slack.CallsTo("oauth.v2.access").Single().Token);
        var identity = await client.WithAccessToken(installed.AccessToken).Auth.Test(cancel);
        Assert.Equal(("T1", "UBOT1", "BBOT1"), (identity.TeamId, identity.UserId, identity.BotId));

        // Sign in with Slack: the wrapped openid.connect.token has no code_verifier, so a PKCE exchange goes through the generic Post.
        await Assert.ThrowsAsync<SlackException>(() => client.OpenIdApi.Token("client-1", "secret-1", "code-2", "authorization_code", "https://corfedo.test/link", null, cancel));
        Assert.Null(slack.CallsTo("openid.connect.token").Single().Argument("code_verifier"));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "client-1", ["client_secret"] = "secret-1", ["code"] = "code-2", ["grant_type"] = "authorization_code",
            ["redirect_uri"] = "https://corfedo.test/link", ["code_verifier"] = "verifier"
        });
        await Assert.ThrowsAsync<SlackException>(() => client.Post<object>("openid.connect.token", [], form, cancel));
        Assert.Equal("verifier", slack.CallsTo("openid.connect.token")[1].Argument("code_verifier"));
    }
}
