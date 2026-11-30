using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Testing.Slack;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

// The fake's Web API against Slack's documented wire format, driven with a plain HttpClient.
[Trait("Category", "Integration")]
public sealed class SlackFakeWebApiTests
{
    private static readonly SlackBotToken Bot = new("xoxb-one", "A1", "T1", "UBOT1", "BBOT1");

    [Fact]
    public async Task Tokens_are_checked_and_failures_use_the_documented_error_shape()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddBotToken(Bot); slack.AddAppToken("xapp-one", "A1");
        using var http = new HttpClient(slack.CreateHttpHandler());

        Assert.Equal("not_authed", Error(await Call(http, "auth.test", null, new JsonObject())));
        Assert.Equal("invalid_auth", Error(await Call(http, "auth.test", "xoxb-unknown", new JsonObject())));
        Assert.Equal("not_allowed_token_type", Error(await Call(http, "chat.postMessage", "xapp-one", new JsonObject { ["channel"] = "D1", ["text"] = "hi" })));
        Assert.Equal("not_allowed_token_type", Error(await Call(http, "apps.connections.open", Bot.Token, new JsonObject())));
        Assert.Equal("unknown_method", Error(await Call(http, "chat.unknown", Bot.Token, new JsonObject())));

        // Requests addressed to slack.com reach the fake; the token may also be a form argument, as Slack accepts.
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = Bot.Token });
        using var response = await http.PostAsync("https://slack.com/api/auth.test", form, TestContext.Current.CancellationToken);
        var identity = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        Assert.True((bool)identity["ok"]!);
        Assert.Equal(("T1", "UBOT1", "BBOT1"), ((string)identity["team_id"]!, (string)identity["user_id"]!, (string)identity["bot_id"]!));
        Assert.Equal(Bot.Token, slack.CallsTo("auth.test").Last().Token);

        slack.RevokeToken(Bot.Token);
        Assert.Equal("token_revoked", Error(await Call(http, "auth.test", Bot.Token, new JsonObject())));
        Assert.Equal(4, slack.CallsTo("auth.test").Count);
    }

    [Fact]
    public async Task Install_code_is_exchanged_once_with_the_app_credentials()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddOAuthClient(new SlackOAuthClient("A1", "client-1", "secret-1"));
        slack.AddInstallGrant(new SlackInstallGrant("code-1", "client-1", Bot, "chat:write,im:history", "UADMIN", "https://corfedo.test/callback", "verifier"));
        slack.AddInstallGrant(new SlackInstallGrant("code-2", "client-1", Bot with { Token = "xoxb-org" }, "chat:write", "UADMIN", EnterpriseId: "E1", IsEnterpriseInstall: true));
        using var http = new HttpClient(slack.CreateHttpHandler());
        var exchange = new Dictionary<string, string> { ["code"] = "code-1", ["redirect_uri"] = "https://corfedo.test/callback", ["code_verifier"] = "verifier" };

        Assert.Equal("bad_client_secret", Error(await Exchange(http, "client-1", "wrong", exchange)));
        Assert.Equal("invalid_client_id", Error(await Exchange(http, "client-9", "secret-1", exchange)));
        Assert.Equal("bad_redirect_uri", Error(await Exchange(http, "client-1", "secret-1", new(exchange) { ["redirect_uri"] = "https://other.test/" })));
        Assert.Equal("invalid_code_verifier", Error(await Exchange(http, "client-1", "secret-1", new(exchange) { ["code_verifier"] = "other" })));
        Assert.Equal("not_authed", Error(await Call(http, "auth.test", null, new JsonObject())));
        Assert.Equal("invalid_auth", Error(await Call(http, "auth.test", "xoxb-one", new JsonObject())));

        var installed = await Exchange(http, "client-1", "secret-1", exchange);
        Assert.True((bool)installed["ok"]!);
        Assert.Equal(("xoxb-one", "bot", "chat:write,im:history", "UBOT1", "A1", "T1", "UADMIN", false),
            ((string)installed["access_token"]!, (string)installed["token_type"]!, (string)installed["scope"]!, (string)installed["bot_user_id"]!,
                (string)installed["app_id"]!, (string)installed["team"]!["id"]!, (string)installed["authed_user"]!["id"]!, (bool)installed["is_enterprise_install"]!));
        Assert.Equal("invalid_code", Error(await Exchange(http, "client-1", "secret-1", exchange)));
        Assert.True((bool)(await Call(http, "auth.test", "xoxb-one", new JsonObject()))["ok"]!);

        // Client credentials may also be sent as arguments.
        var organisation = await Exchange(http, null, null, new() { ["code"] = "code-2", ["client_id"] = "client-1", ["client_secret"] = "secret-1" });
        Assert.True((bool)organisation["is_enterprise_install"]!);
        Assert.Equal("E1", (string)organisation["enterprise"]!["id"]!);
    }

    [Fact]
    public async Task Streams_follow_the_documented_rules()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddBotToken(Bot); slack.AddBotToken(new SlackBotToken("xoxb-other-app", "A2", "T1", "UBOT2", "BBOT2"));
        using var http = new HttpClient(slack.CreateHttpHandler());

        Assert.Equal("missing_recipient_user_id", Error(await Call(http, "chat.startStream", Bot.Token, new JsonObject { ["channel"] = "C1", ["thread_ts"] = "1.1" })));
        Assert.Equal("invalid_thread_ts", Error(await Call(http, "chat.startStream", Bot.Token, new JsonObject { ["channel"] = "D1" })));
        Assert.Equal("cannot_provide_both_markdown_text_and_chunks", Error(await Call(http, "chat.startStream", Bot.Token,
            new JsonObject { ["channel"] = "D1", ["thread_ts"] = "1.1", ["markdown_text"] = "a", ["chunks"] = new JsonArray() })));

        var started = await Call(http, "chat.startStream", Bot.Token, new JsonObject
        {
            ["channel"] = "C1", ["thread_ts"] = "1.1", ["recipient_user_id"] = "U1", ["recipient_team_id"] = "T1",
            ["chunks"] = new JsonArray(new JsonObject { ["type"] = "markdown_text", ["text"] = "Hello " })
        });
        var ts = (string)started["ts"]!;
        Assert.Equal("C1", (string)started["channel"]!);
        // Form-encoded chunks are a JSON string, as Slack accepts arrays in a form body.
        using (var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["channel"] = "C1", ["ts"] = ts,
            ["chunks"] = """[{"type":"task_update","id":"t1","title":"Search","status":"in_progress"},{"type":"markdown_text","text":"world"}]"""
        }))
            Assert.True((bool)(await Send(http, "chat.appendStream", Bot.Token, form))["ok"]!);
        Assert.Equal("streaming_mode_mismatch", Error(await Call(http, "chat.appendStream", Bot.Token, new JsonObject { ["channel"] = "C1", ["ts"] = ts, ["markdown_text"] = "x" })));
        Assert.Equal("markdown_text_or_chunks_required", Error(await Call(http, "chat.appendStream", Bot.Token, new JsonObject { ["channel"] = "C1", ["ts"] = ts })));
        Assert.Equal("message_not_owned_by_app", Error(await Call(http, "chat.appendStream", "xoxb-other-app",
            new JsonObject { ["channel"] = "C1", ["ts"] = ts, ["chunks"] = new JsonArray() })));
        Assert.Equal("msg_too_long", Error(await Call(http, "chat.appendStream", Bot.Token, new JsonObject
        {
            ["channel"] = "C1", ["ts"] = ts, ["chunks"] = new JsonArray(new JsonObject { ["type"] = "markdown_text", ["text"] = new string('x', 12_000) })
        })));

        await Call(http, "agents.sessions.setStatus", Bot.Token, new JsonObject { ["channel_id"] = "C1", ["thread_ts"] = "1.1", ["status"] = "processing" });
        var stopped = await Call(http, "chat.stopStream", Bot.Token, new JsonObject
        {
            ["channel"] = "C1", ["ts"] = ts, ["blocks"] = new JsonArray(new JsonObject { ["type"] = "context_actions" })
        });
        Assert.Equal("Hello world", (string)stopped["message"]!["text"]!);
        Assert.Equal("message_not_in_streaming_state", Error(await Call(http, "chat.appendStream", Bot.Token,
            new JsonObject { ["channel"] = "C1", ["ts"] = ts, ["chunks"] = new JsonArray() })));
        var stream = Assert.Single(slack.Streams);
        Assert.Equal((SlackStreamState.Stopped, "chunks", "Hello world", 1, 3, "U1"), (stream.State, stream.Mode, stream.Text, stream.Appends, stream.Chunks.Count, stream.RecipientUserId));
        Assert.Equal("in_progress", (string)stream.Chunks[1]["status"]!);
        Assert.Equal("active", slack.FindSession("C1", "1.1")!.Status);

        var direct = (string)(await Call(http, "chat.startStream", Bot.Token, new JsonObject { ["channel"] = "D1", ["thread_ts"] = "2.2", ["markdown_text"] = "a" }))["ts"]!;
        slack.StopStreamByUser("D1", direct);
        Assert.Equal("stopped_by_user", Error(await Call(http, "chat.appendStream", Bot.Token, new JsonObject { ["channel"] = "D1", ["ts"] = direct, ["markdown_text"] = "b" })));
    }

    [Fact]
    public async Task Sessions_prompts_and_messages_are_recorded()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddBotToken(Bot);
        using var http = new HttpClient(slack.CreateHttpHandler());

        Assert.Equal("thread_ts_required", Error(await Call(http, "agents.sessions.setStatus", Bot.Token, new JsonObject { ["channel_id"] = "D1", ["status"] = "processing" })));
        Assert.Equal("invalid_status", Error(await Call(http, "agents.sessions.setStatus", Bot.Token, new JsonObject { ["channel_id"] = "D1", ["thread_ts"] = "1.1", ["status"] = "busy" })));
        var created = await Call(http, "agents.sessions.setStatus", Bot.Token, new JsonObject
        {
            ["channel_id"] = "D1", ["thread_ts"] = "1.1", ["status"] = "processing", ["title"] = "First", ["initiator_user_id"] = "U1"
        });
        Assert.Equal(("processing", "processing", "First"), ((string)created["status"]!, (string)created["agent_status"]!, (string)created["title"]!));
        // The title applies only when the session is created.
        await Call(http, "agents.sessions.setStatus", Bot.Token, new JsonObject { ["channel_id"] = "D1", ["thread_ts"] = "1.1", ["status"] = "suspended", ["title"] = "Ignored" });
        Assert.Equal(new SlackSession("D1", "1.1", "suspended", "First", "U1"), slack.FindSession("D1", "1.1"));

        var prompts = new JsonArray([.. Enumerable.Range(1, 5).Select(i => (JsonNode)new JsonObject { ["title"] = $"T{i}", ["message"] = $"M{i}" })]);
        Assert.Equal("invalid_arguments", Error(await Call(http, "assistant.threads.setSuggestedPrompts", Bot.Token, new JsonObject { ["channel_id"] = "D1", ["prompts"] = prompts.DeepClone() })));
        prompts.RemoveAt(4);
        Assert.True((bool)(await Call(http, "assistant.threads.setSuggestedPrompts", Bot.Token, new JsonObject { ["channel_id"] = "D1", ["title"] = "Try", ["prompts"] = prompts }))["ok"]!);
        var recorded = Assert.Single(slack.SuggestedPrompts);
        Assert.Equal(("D1", null, "Try", 4), (recorded.ChannelId, recorded.ThreadTs, recorded.Title, recorded.Prompts.Count));

        Assert.Equal("no_text", Error(await Call(http, "chat.postMessage", Bot.Token, new JsonObject { ["channel"] = "D1" })));
        var posted = await Call(http, "chat.postMessage", Bot.Token, new JsonObject
        {
            ["channel"] = "D1", ["thread_ts"] = "1.1", ["text"] = "fallback", ["blocks"] = new JsonArray(new JsonObject { ["type"] = "markdown", ["text"] = "**a**" })
        });
        var message = Assert.Single(slack.Messages);
        Assert.Equal(((string)posted["ts"]!, "1.1", "A1", "markdown"), (message.Ts, message.ThreadTs, message.AppId, (string)message.Blocks![0]!["type"]!));
    }

    [Fact]
    public async Task External_upload_completes_once_into_a_thread()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddBotToken(Bot);
        using var http = new HttpClient(slack.CreateHttpHandler());

        var url = await Call(http, "files.getUploadURLExternal", Bot.Token, new JsonObject { ["filename"] = "answer.md", ["length"] = "5", ["alt_txt"] = "Answer" });
        var fileId = (string)url["file_id"]!;
        Assert.Equal("file_not_found", Error(await Call(http, "files.completeUploadExternal", Bot.Token, new JsonObject { ["files"] = new JsonArray(new JsonObject { ["id"] = fileId }) })));

        using var upload = await http.PostAsync((string)url["upload_url"]!, new ByteArrayContent("hello"u8.ToArray()), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        Assert.Equal("text/plain", upload.Content.Headers.ContentType!.MediaType);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["files"] = $$"""[{"id":"{{fileId}}","title":"Answer"}]""", ["channel_id"] = "D1", ["thread_ts"] = "1.1"
        });
        var completed = await Send(http, "files.completeUploadExternal", Bot.Token, form);
        Assert.Equal(fileId, (string)completed["files"]![0]!["id"]!);
        Assert.Equal("file_not_found", Error(await Call(http, "files.completeUploadExternal", Bot.Token, new JsonObject { ["files"] = new JsonArray(new JsonObject { ["id"] = fileId }) })));

        var file = Assert.Single(slack.Files);
        Assert.Equal(("answer.md", 5, "Answer", "hello", true, "Answer", "D1", "1.1"),
            (file.FileName, file.Length, file.AltText, Encoding.UTF8.GetString(file.Content!), file.Completed, file.Title, file.ChannelId, file.ThreadTs));
        Assert.Single(slack.CallsTo(SlackFake.UploadMethod));
    }

    [Fact]
    public async Task Faults_rate_limit_fail_delay_or_drop_the_response_after_recording()
    {
        await using var slack = await SlackFake.StartAsync();
        slack.AddBotToken(Bot);
        using var http = new HttpClient(slack.CreateHttpHandler());
        var start = new JsonObject { ["channel"] = "D1", ["thread_ts"] = "1.1", ["markdown_text"] = "a" };

        slack.Inject("chat.startStream", SlackFault.RateLimited(TimeSpan.FromSeconds(7)));
        using (var limited = await Post(http, "chat.startStream", Bot.Token, start))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(7), limited.Headers.RetryAfter!.Delta);
        }
        slack.Inject("chat.startStream", SlackFault.Error("invalid_auth"));
        Assert.Equal("invalid_auth", Error(await Call(http, "chat.startStream", Bot.Token, start)));
        Assert.Empty(slack.Streams);

        slack.Inject("chat.startStream", SlackFault.Delay(TimeSpan.FromMilliseconds(300)));
        var clock = Stopwatch.StartNew();
        var ts = (string)(await Call(http, "chat.startStream", Bot.Token, start))["ts"]!;
        // Timers count coarse whole-millisecond ticks, so a 300 ms delay can end slightly early by the stopwatch.
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(290), $"{clock.Elapsed} for a 300 ms delay");

        // The append is applied and recorded, but its response is lost: the caller cannot tell whether it happened.
        slack.Inject("chat.appendStream", SlackFault.DropResponse);
        await Assert.ThrowsAsync<HttpRequestException>(() => Call(http, "chat.appendStream", Bot.Token, new JsonObject { ["channel"] = "D1", ["ts"] = ts, ["markdown_text"] = "b" }));
        Assert.Equal("b", Assert.Single(slack.CallsTo("chat.appendStream")).Argument("markdown_text"));
        Assert.Equal(("ab", 1), (Assert.Single(slack.Streams).Text, Assert.Single(slack.Streams).Appends));
        Assert.Equal(3, slack.CallsTo("chat.startStream").Count);
    }

    private static async Task<JsonObject> Call(HttpClient http, string method, string? token, JsonObject arguments)
    {
        using var response = await Post(http, method, token, arguments);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
    }

    private static Task<HttpResponseMessage> Post(HttpClient http, string method, string? token, JsonObject arguments)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"https://slack.com/api/{method}") { Content = JsonContent.Create(arguments) };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<JsonObject> Send(HttpClient http, string method, string token, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://slack.com/api/{method}") { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
    }

    private static async Task<JsonObject> Exchange(HttpClient http, string? clientId, string? clientSecret, Dictionary<string, string> fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://slack.com/api/oauth.v2.access") { Content = new FormUrlEncodedContent(fields) };
        if (clientId is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")));
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
    }

    private static string? Error(JsonObject response)
    {
        Assert.False((bool)response["ok"]!);
        return (string?)response["error"];
    }
}
