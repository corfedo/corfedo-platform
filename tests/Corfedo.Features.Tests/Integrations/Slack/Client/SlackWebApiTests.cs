using System.Text.Json.Nodes;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Testing.Slack;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

// Corfedo's outbound Slack methods against the fake: streams with task updates, messages with plan blocks, sessions and prompts.
[Trait("Category", "Integration")]
public sealed class SlackWebApiTests
{
    private static readonly SlackBotToken Bot = new("xoxb-one", "A1", "T1", "UBOT1", "BBOT1");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_stream_carries_text_and_task_updates_and_stops_with_the_session_status()
    {
        await using var slack = await SlackFake.StartAsync(); slack.AddBotToken(Bot);
        using var http = new HttpClient(slack.CreateHttpHandler());
        var api = new SlackWebApi(http);

        var ts = await api.StartStreamAsync(Bot.Token, "C1", "1.1", "U1", "T1",
            new() { Markdown = "Looking", Tasks = [new() { Id = "t1", Title = "Search code", State = SlackTaskState.InProgress }] }, Ct);
        await api.AppendStreamAsync(Bot.Token, "C1", ts, new() { Markdown = " here.", Tasks = [new() { Id = "t1", Title = "Search code", State = SlackTaskState.Complete }] }, Ct);
        await api.StopStreamAsync(Bot.Token, "C1", ts, new(), SlackSessionStatus.Processing, Ct);

        var stream = Assert.Single(slack.Streams);
        Assert.Equal((SlackStreamState.Stopped, "Looking here.", "U1", "T1"), (stream.State, stream.Text, stream.RecipientUserId, stream.RecipientTeamId));
        Assert.Equal(["in_progress", "complete"], stream.Chunks.Where(x => (string?)x["type"] == "task_update").Select(x => (string?)x["status"]));
        Assert.Null(slack.CallsTo("chat.stopStream").Single().Arguments["chunks"]);
        Assert.Equal("processing", slack.CallsTo("chat.stopStream").Single().Argument("session_status"));

        slack.Inject("chat.appendStream", SlackFault.RateLimited(TimeSpan.FromSeconds(3)));
        var other = await api.StartStreamAsync(Bot.Token, "D1", "2.2", "U1", "T1", new() { Markdown = "a" }, Ct);
        var limited = await Assert.ThrowsAsync<SlackCallFailure>(() => api.AppendStreamAsync(Bot.Token, "D1", other, new() { Markdown = "b" }, Ct));
        Assert.Equal((SlackCallFailure.RateLimited, TimeSpan.FromSeconds(3), true), (limited.ErrorCode, limited.RetryAfter, limited.Transient));
        slack.Inject("chat.appendStream", SlackFault.DropResponse);
        Assert.Equal(SlackCallFailure.Unreachable, (await Assert.ThrowsAsync<SlackCallFailure>(() =>
            api.AppendStreamAsync(Bot.Token, "D1", other, new() { Markdown = "c" }, Ct))).ErrorCode);
        slack.StopStreamByUser("D1", other);
        Assert.Equal("stopped_by_user", (await Assert.ThrowsAsync<SlackCallFailure>(() =>
            api.AppendStreamAsync(Bot.Token, "D1", other, new() { Markdown = "d" }, Ct))).ErrorCode);
    }

    [Fact]
    public async Task A_progress_message_carries_a_plan_and_is_updated_in_place()
    {
        await using var slack = await SlackFake.StartAsync(); slack.AddBotToken(Bot); slack.AddBotToken(Bot with { Token = "xoxb-other", AppId = "A2" });
        using var http = new HttpClient(slack.CreateHttpHandler());
        var api = new SlackWebApi(http);

        var ts = await api.PostMessageAsync(Bot.Token, "D1", "1.1", "", "Working on it",
            [new() { Id = "t1", Title = "Search code", State = SlackTaskState.InProgress }, new() { Id = "t2", Title = "Read file", State = SlackTaskState.Pending }], Ct);
        await api.UpdateMessageAsync(Bot.Token, "D1", ts, "", "Done",
            [new() { Id = "t1", Title = "Search code", State = SlackTaskState.Complete }, new() { Id = "t2", Title = "Read file", State = SlackTaskState.Error }], Ct);
        var answer = await api.PostMessageAsync(Bot.Token, "D1", "1.1", "The index is built in `indexer`.\n\nMore.", null, [], Ct);

        var progress = slack.Messages.Single(x => x.Ts == ts);
        Assert.Equal((1, "Done", "1.1"), (progress.Updates, progress.Text, progress.ThreadTs));
        var plan = (JsonObject)progress.Blocks![0]!;
        Assert.Equal(("plan", "Done"), ((string?)plan["type"], (string?)plan["title"]));
        Assert.Equal(["complete", "error"], plan["tasks"]!.AsArray().Select(x => (string?)x!["status"]));
        var final = slack.Messages.Single(x => x.Ts == answer);
        Assert.Equal(("The index is built in `indexer`.", "markdown"), (final.Text, (string?)final.Blocks![0]!["type"]));
        Assert.Equal("cant_update_message", (await Assert.ThrowsAsync<SlackCallFailure>(() =>
            api.UpdateMessageAsync("xoxb-other", "D1", ts, "x", null, [], Ct))).ErrorCode);
    }

    [Fact]
    public async Task A_users_name_is_their_display_name_or_their_full_name_when_none_is_set()
    {
        await using var slack = await SlackFake.StartAsync(); slack.AddBotToken(Bot);
        slack.AddUser(new("U1", "ada", "Ada Lovelace", "Ada"));
        slack.AddUser(new("U2", "grace", "Grace Hopper"));
        using var http = new HttpClient(slack.CreateHttpHandler());
        var api = new SlackWebApi(http);

        Assert.Equal("Ada", await api.UserNameAsync(Bot.Token, "U1", Ct));
        Assert.Equal("Grace Hopper", await api.UserNameAsync(Bot.Token, "U2", Ct));
        Assert.Equal("user_not_found", (await Assert.ThrowsAsync<SlackCallFailure>(() => api.UserNameAsync(Bot.Token, "U3", Ct))).ErrorCode);
    }

    [Fact]
    public async Task Session_status_title_and_suggested_prompts()
    {
        await using var slack = await SlackFake.StartAsync(); slack.AddBotToken(Bot);
        using var http = new HttpClient(slack.CreateHttpHandler());
        var api = new SlackWebApi(http);

        await api.SetSessionStatusAsync(Bot.Token, "D1", "1.1", SlackSessionStatus.Processing, "Index question", "U1", Ct);
        await api.SetSessionStatusAsync(Bot.Token, "D1", "1.1", SlackSessionStatus.Active, null, null, Ct);
        await api.SetSuggestedPromptsAsync(Bot.Token, "D1", "Try asking", [new() { Title = "Overview", Message = "Give me an overview" }], Ct);

        Assert.Equal(new SlackSession("D1", "1.1", "active", "Index question", "U1"), slack.FindSession("D1", "1.1"));
        var prompts = Assert.Single(slack.SuggestedPrompts);
        Assert.Equal((null, "Try asking", "Give me an overview"), (prompts.ThreadTs, prompts.Title, (string?)prompts.Prompts[0]!["message"]));
    }
}
