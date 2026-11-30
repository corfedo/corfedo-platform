using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Channel.Integrations.Teams.Credentials;
using Corfedo.Channel.Integrations.Teams.Relay;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Teams.Apps;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;
using static Corfedo.Channel.Integrations.Tests.Teams.TeamsRelayTests;
using TeamsDelivery = Corfedo.Data.Entities.Integrations.TeamsDelivery;

namespace Corfedo.Channel.Integrations.Tests.Teams;

/// <summary>
/// The Teams relay's answers in a personal chat's thread: the progress message and the answer's messages posted under the question, with no
/// stream. Gateway and AI API run in process, Teams is its fake, and the test writes the run's journal in place of an executor.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TeamsThreadRelayTests
{
    private const string Tenant = TeamsSetup.Tenant;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_answer_in_a_thread_shows_its_current_step_in_a_progress_message_that_is_deleted_after_the_answer_with_citations_and_the_ai_label()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams, personalChatThreads: true);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var question = setup.Activities.PersonalMessage(chat, alex, "Where is the index built?");
        var root = (string)question["id"]!;
        var run = await AskAsync(fixture, host, setup, question);

        // The progress message is the first sign that the question arrived; it shows the step that runs.
        await teams.WaitUntilAsync(() => teams.ThreadActivities(chat, root).Count == 1);
        var progress = teams.ThreadActivities(chat, root)[0];
        Assert.Equal(TeamsRelayDelivery.Working, progress.Text);
        var agent = await RootAsync(fixture, run);
        var tool = Guid.NewGuid();
        await AppendAsync(fixture, run, new StepCompletedEvent { AgentInstanceId = agent, StepNumber = 1, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
            new ToolStartedEvent { AgentInstanceId = agent, ToolInvocationId = tool, Name = "search_code", Arguments = "{}" });
        await teams.WaitUntilAsync(() => teams.Activity(progress.Id)!.Text == "Search code…");
        await AppendAsync(fixture, run, new ToolCompletedEvent { AgentInstanceId = agent, ToolInvocationId = tool, ResultCount = 1, DurationMilliseconds = 2 },
            new TextDeltaEvent { StepNumber = 2, Text = "It is built [in the indexer](cite:c1:10-20)." });
        await CiteAsync(fixture, run, 1, "src/Indexer.cs", 10, 20);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var shown = teams.ThreadActivities(chat, root);
        Assert.Equal([progress.Id, shown[1].Id], shown.Select(x => x.Id));
        // The answer is a new message, which notifies; the progress message is deleted after it.
        Assert.True(shown[0].Deleted);
        Assert.False(shown[1].Deleted);
        Assert.Equal(("It is built in the indexer [1].", "extendedmarkdown"), (shown[1].Text, (string?)shown[1].Activity["textFormat"]));
        Assert.Contains("AIGeneratedContent", Entity(shown[1].Activity, "https://schema.org/Message")["additionalType"]!.ToJsonString(), StringComparison.Ordinal);
        // No stream and nothing at the top level; every post goes to the thread by the chat's ID and replies to the question, and the edits
        // and the deletion name the message alone.
        Assert.Empty(teams.Streams);
        Assert.Empty(teams.Activities(chat.Id));
        Assert.Empty(teams.CallsTo(TeamsOperations.SendActivity));
        var posts = teams.CallsTo(TeamsOperations.SendReplyChainActivity);
        Assert.Equal(2, posts.Count);
        Assert.All(posts, x => Assert.Equal(($"/v3/conversations/{chat.ChatId}/replyChains/{root}", root),
            (Uri.UnescapeDataString(x.Path[x.Path.IndexOf("/v3/", StringComparison.Ordinal)..]), (string?)x.Json?["replyToId"])));
        Assert.All(teams.CallsTo(TeamsOperations.UpdateActivity).Concat(teams.CallsTo(TeamsOperations.DeleteActivity)), x => Assert.EndsWith(
            $"/v3/conversations/{chat.ChatId}/activities/{progress.Id}", Uri.UnescapeDataString(x.Path), StringComparison.Ordinal));
        var calls = teams.Calls.ToList();
        Assert.True(calls.FindLastIndex(x => x.Operation == TeamsOperations.SendReplyChainActivity) < calls.FindIndex(x => x.Operation == TeamsOperations.DeleteActivity));
        Assert.Equal((true, IntegrationRunEnding.Completed), await ShownAsync(fixture, run));
        await using var db = fixture.TenantDb();
        var delivery = await db.TeamsDeliveries.SingleAsync(Ct);
        Assert.Equal((TeamsDeliveryState.Finished, progress.Id, (string?)null, 1), (delivery.State, delivery.ProgressMessageId, delivery.StreamId, delivery.AnswerMessages));
    }

    [Fact]
    public async Task A_run_that_ended_before_the_relay_read_it_gets_only_its_answer_split_into_messages_in_the_thread()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        var answer = $"# One\n\n{Words(1500)}\n\n# Two\n\n{Words(1500)}";
        var (run, chat, root) = await TakenOverAsync(fixture, teams, (_, _, _, _, _) => Task.CompletedTask, answer);
        await using var host = await StartRelayAsync(fixture, teams, Options with { MessageBytes = 4 * 1024 });
        await DeliveredAsync(fixture, run);

        var shown = teams.ThreadActivities(chat, root);
        Assert.Equal(2, shown.Count);
        Assert.StartsWith("# One", shown[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("# Two", shown[1].Text, StringComparison.Ordinal);
        Assert.All(shown, x => Assert.True(Encoding.Unicode.GetByteCount(x.Text!) <= 4 * 1024));
        Assert.Empty(teams.Activities(chat.Id));
        await using var db = fixture.TenantDb();
        Assert.Null((await db.TeamsDeliveries.SingleAsync(Ct)).ProgressMessageId);
    }

    // Between the progress message's post and its commit, a takeover posts another one; the first stays as it was. With its ID committed,
    // the takeover continues it. The progress message the delivery knows is deleted after the answer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_takeover_continues_a_known_progress_message_and_posts_another_when_its_id_was_not_committed(bool committed)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        string? posted = null;
        var (run, chat, root) = await TakenOverAsync(fixture, teams, async (inbound, setup, chat, root, delivery) =>
        {
            var access = (await inbound.Services.GetRequiredService<TeamsAppTokens>().ForAsync(setup.Installation.AppId, Ct))!;
            posted = await inbound.Services.GetRequiredService<TeamsConnector>().SendAsync(access.Token, teams.ServiceUrl(Tenant), chat.ChatId!,
                new MessageActivityInput().WithText(TeamsRelayDelivery.Working, TextFormats.ExtendedMarkdown), false, Ct, root);
            if (committed) (delivery.State, delivery.ProgressMessageId) = (TeamsDeliveryState.LongRun, posted);
            else delivery.State = TeamsDeliveryState.Starting;
        }, answer: null);
        await using var host = await StartRelayAsync(fixture, teams);
        if (!committed) await teams.WaitUntilAsync(() => teams.ThreadActivities(chat, root).Count == 2);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index is built" });
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var shown = teams.ThreadActivities(chat, root).Where(x => !x.Deleted).Select(x => x.Text).ToList();
        Assert.Equal(committed ? ["The index is built"] : [TeamsRelayDelivery.Working, "The index is built"], shown);
        Assert.Equal(committed, teams.Activity(posted!)!.Deleted);
        Assert.Equal(2 + (committed ? 0 : 1), teams.ThreadActivities(chat, root).Count);
        await using var db = fixture.TenantDb();
        Assert.Equal((IntegrationDeliveryState.Delivered, 0), (await db.IntegrationDeliveries.SingleAsync(Ct)) is var x ? (x.State, x.Attempts) : default);
    }

    [Fact]
    public async Task A_deletion_while_the_thread_shows_progress_closes_the_progress_message_with_a_note_and_withdraws_the_delivery()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams, relay: RelayPolicy with { FailureBackoff = TimeSpan.FromMinutes(1) });
        var (setup, alex) = await SetUpAsync(fixture, host, teams, personalChatThreads: true);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var question = setup.Activities.PersonalMessage(chat, alex, "Where?");
        var run = await AskAsync(fixture, host, setup, question);
        await RunningAsync(fixture, host, run);
        await teams.WaitUntilAsync(() => teams.ThreadActivities(chat, (string)question["id"]!).Count == 1);

        await host.Invoker.InvokeAsync(new DeleteConversationRequest { ConversationId = await ConversationAsync(fixture, run) },
            new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), Ct);
        await EndedAsync(fixture, run, IntegrationDeliveryState.Withdrawn);

        Assert.Equal(TeamsRelayDelivery.DeletedNote, Assert.Single(teams.ThreadActivities(chat, (string)question["id"]!)).Text);
        await using var db = fixture.TenantDb();
        Assert.False(await db.IntegrationSessions.AnyAsync(Ct));
    }

    // A tenant that names a thread's root and refuses the thread (microsoft/teams-sdk#3086), and a root Teams no longer has. A question the
    // person deletes is not refused: its thread stays and takes the answer.
    [Theory]
    [InlineData(true, "BadArgument")]
    [InlineData(false, "ActivityNotFoundInConversation")]
    public async Task A_thread_teams_refuses_fails_the_delivery_with_teams_code_and_cancels_the_run(bool threadsRefused, string code)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        var (run, chat, root) = await TakenOverAsync(fixture, teams, async (inbound, _, chat, root, delivery) =>
        {
            await RunningAsync(fixture, inbound, delivery.RunId);
            if (threadsRefused) chat.ThreadsRefused = true;
            else teams.RemoveUserMessage(chat, root);
        }, answer: null);
        await using var host = await StartRelayAsync(fixture, teams);
        await EndedAsync(fixture, run, IntegrationDeliveryState.Failed);

        await using var db = fixture.TenantDb();
        Assert.Equal(code, (await db.IntegrationDeliveries.SingleAsync(Ct)).LastErrorCode);
        Assert.NotNull((await db.AgentRuns.SingleAsync(Ct)).CancellationRequestedAt);
        // Nothing moves to the top level.
        Assert.Empty(teams.Activities(chat.Id));
        Assert.Empty(teams.ThreadActivities(chat, root));
    }

    [Fact]
    public async Task Two_threads_of_one_chat_are_answered_at_once_within_teams_request_limit_for_the_chat()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        teams.LimitConversations(2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams, personalChatThreads: true);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var (first, second) = (setup.Activities.PersonalMessage(chat, alex, "One?"), setup.Activities.PersonalMessage(chat, alex, "Two?"));
        var runs = new[] { await AskAsync(fixture, host, setup, first), await AskAsync(fixture, host, setup, second) };
        foreach (var run in runs) await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "Answer " + run.ToString("N")[..4] });
        foreach (var run in runs) await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        foreach (var run in runs) await DeliveredAsync(fixture, run);

        foreach (var (question, run) in new[] { first, second }.Zip(runs))
            Assert.Equal(["Answer " + run.ToString("N")[..4]], teams.ThreadActivities(chat, (string)question["id"]!).Select(x => x.Text).TakeLast(1));
        // Throttled requests waited for Retry-After; no attempt failed.
        await using var db = fixture.TenantDb();
        Assert.All(await db.IntegrationDeliveries.ToListAsync(Ct), x => Assert.Equal((IntegrationDeliveryState.Delivered, 0), (x.State, x.Attempts)));
    }

    [Fact]
    public async Task Group_chats_channels_and_copilot_conversations_stream_as_before_where_personal_chats_answer_in_threads()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams, IntegrationChannelMode.All, personalChatThreads: true);
        var group = teams.AddGroupChat(setup.Bot, [alex, teams.AddUser(Tenant, "Blake Tester")]);
        var team = teams.AddTeam(setup.Bot, [alex], "Platform", "Build");
        var copilot = teams.AddGroupChat(setup.Bot, [alex], copilot: true);
        JsonObject[] questions = [setup.Activities.GroupChatMention(group, alex, "One?"), setup.Activities.ChannelMention(team.Channel("Build"), alex, "Two?"),
            setup.Activities.CopilotMessage(copilot, alex, "Three?")];
        var runs = new List<Guid>();
        foreach (var question in questions) runs.Add(await AskAsync(fixture, host, setup, question));
        await teams.WaitUntilAsync(() => teams.Streams.Count == 3);
        foreach (var run in runs) await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        foreach (var run in runs) await DeliveredAsync(fixture, run);

        Assert.Equal(questions.Select(x => (string)x["conversation"]!["id"]!).Order(), teams.Streams.Select(x => x.ConversationId).Order());
        Assert.All(teams.Streams, x => Assert.Equal(TeamsStreamState.Final, x.State));
        Assert.Empty(teams.CallsTo(TeamsOperations.SendReplyChainActivity));
        await using var db = fixture.TenantDb();
        Assert.All(await db.IntegrationDeliveries.ToListAsync(Ct), x => Assert.Equal("", x.ExternalThreadId));
    }

    // A personal chat question asked where personal chats are answered in threads, whose run wrote the answer (null: none yet, and the run is
    // still in progress) and, with an answer, completed; its delivery another relay held: the test sends what that relay showed and records
    // its state, and its lease expired.
    private static async Task<(Guid Run, TeamsFakeConversation Chat, string Root)> TakenOverAsync(IdentityFixture fixture, TeamsFake teams,
        Func<IntegrationHosts, TeamsSetup, TeamsFakeConversation, string, TeamsDelivery, Task> shown, string? answer = "The index is built")
    {
        await using var inbound = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, inbound, teams, personalChatThreads: true);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var question = setup.Activities.PersonalMessage(chat, alex, "Where?");
        var root = (string)question["id"]!;
        var run = await AskAsync(fixture, inbound, setup, question);
        if (answer is not null)
        {
            await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = answer });
            await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        }
        await ExpiredLeaseAsync(inbound, run);
        await using var db = fixture.TenantDb();
        var delivery = await db.TeamsDeliveries.SingleAsync(Ct);
        await shown(inbound, setup, chat, root, delivery);
        await db.SaveChangesAsync(Ct);
        return (run, chat, root);
    }
}
