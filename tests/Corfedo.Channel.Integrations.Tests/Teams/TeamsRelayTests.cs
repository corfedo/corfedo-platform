using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Teams.Composition;
using Corfedo.Channel.Integrations.Teams.Credentials;
using Corfedo.Channel.Integrations.Teams.Relay;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Teams;
using TeamsDelivery = Corfedo.Data.Entities.Integrations.TeamsDelivery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Teams.Apps;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;

namespace Corfedo.Channel.Integrations.Tests.Teams;

/// <summary>
/// The Teams relay's streamed answers in the integrations role, with Gateway and AI API in process, Teams as its fake and the run's journal
/// written by the test in place of an executor. Its installations answer personal chats at their top level, where answers stream as in every
/// other conversation; answers in a personal chat's thread are <see cref="TeamsThreadRelayTests"/>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TeamsRelayTests
{
    private const string Tenant = TeamsSetup.Tenant;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static readonly TeamsRelayOptions Options = new() { Interval = TimeSpan.FromMilliseconds(200), Update = TimeSpan.FromMilliseconds(100) };

    [Fact]
    public async Task A_personal_chat_answer_shows_each_step_in_informative_updates_and_ends_with_citations_and_the_ai_label()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var question = setup.Activities.PersonalMessage(chat, alex, "Where is the index built?");
        var run = await AskAsync(fixture, host, setup, question);

        // The stream opens before any tool call; then the current tool call is the informative update.
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);
        Assert.Equal(TeamsRelayDelivery.Working, teams.Streams[0].Informative);
        var root = await RootAsync(fixture, run);
        var tool = Guid.NewGuid();
        await AppendAsync(fixture, run, new StepCompletedEvent { AgentInstanceId = root, StepNumber = 1, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
            new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = tool, Name = "search_code", Arguments = "{}" });
        await teams.WaitUntilAsync(() => teams.Streams[0].Informative == "Search code…");
        await AppendAsync(fixture, run, new ToolCompletedEvent { AgentInstanceId = root, ToolInvocationId = tool, ResultCount = 1, DurationMilliseconds = 2 });
        // The step being written may be the answer: its text does not show.
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 2, Text = "Found it.\r\n \r\nI'll read the indexer\r\nto confirm." });
        await teams.WaitUntilAsync(() => teams.Streams[0].Informative == TeamsRelayDelivery.Working);
        var read = Guid.NewGuid();
        await AppendAsync(fixture, run, new StepCompletedEvent { AgentInstanceId = root, StepNumber = 2, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
            new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = read, Name = "read_file", Arguments = "{}" });
        await teams.WaitUntilAsync(() => teams.Streams[0].Informative == "Read file…");
        // Once the run continued after it with tool calls, a step's latest paragraph shows while no tool call runs.
        await AppendAsync(fixture, run, new ToolCompletedEvent { AgentInstanceId = root, ToolInvocationId = read, ResultCount = 1, DurationMilliseconds = 2 });
        await teams.WaitUntilAsync(() => teams.Streams[0].Informative == "I'll read the indexer to confirm.");
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 3, Text = "It is built [in the indexer](cite:c1:10-20) and [docs](https://example.com/x)." });
        await CiteAsync(fixture, run, 1, "src/Indexer.cs", 10, 20);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(teams.Streams);
        // No text streamed; the final message is the answer, its citation marked and numbered as Web's Sources list numbers it.
        Assert.Equal((TeamsStreamState.Final, ""), (stream.State, stream.Text));
        var final = stream.Final!;
        Assert.Equal(("It is built in the indexer [1] and [docs](https://example.com/x).", "extendedmarkdown"), ((string?)final["text"], (string?)final["textFormat"]));
        var message = Entity(final, "https://schema.org/Message");
        Assert.Contains("AIGeneratedContent", message["additionalType"]!.AsArray().Select(x => (string?)x));
        var claim = Assert.Single(message["citation"]!.AsArray())!;
        Assert.Equal((1, "Indexer.cs:10–20", "Source Code"), ((int)claim["position"]!, (string?)claim["appearance"]!["name"], (string?)claim["appearance"]!["image"]?["name"]));
        Assert.StartsWith($"/threads/{await ConversationAsync(fixture, run):D}?preview=source.", new Uri((string)claim["appearance"]!["url"]!).PathAndQuery,
            StringComparison.Ordinal);
        // No feedback control until run feedback exists for every channel.
        Assert.Null(final["channelData"]?["feedbackLoopEnabled"]);
        // No update showed the answer, and every request replies to the question.
        Assert.DoesNotContain(StreamRequests(teams), x => ((string?)x.Json?["text"])?.Contains("built", StringComparison.Ordinal) == true);
        Assert.All(StreamRequests(teams).Concat(teams.CallsTo(TeamsOperations.SendActivity).Where(x => (string?)x.Json?["type"] == "message")),
            x => Assert.Equal((string?)question["id"], (string?)x.Json?["replyToId"]));
        // Stream requests are at least the interval apart.
        var requests = StreamRequests(teams).Select(x => x.ReceivedAt).ToList();
        Assert.All(requests.Zip(requests.Skip(1)), x => Assert.True(x.Second - x.First >= Options.Interval - TimeSpan.FromMilliseconds(20)));
        Assert.Equal([stream.Id], teams.Activities(chat.Id).Select(x => x.Id));
        Assert.Equal((true, IntegrationRunEnding.Completed), await ShownAsync(fixture, run));
        await using var db = fixture.TenantDb();
        var teamsDelivery = await db.TeamsDeliveries.SingleAsync(Ct);
        Assert.Equal((TeamsDeliveryState.Finished, stream.Id, 1), (teamsDelivery.State, teamsDelivery.StreamId, teamsDelivery.AnswerMessages));
    }

    [Fact]
    public async Task A_stop_by_another_member_of_a_group_chat_cancels_the_run_and_nothing_more_is_sent()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams, IntegrationChannelMode.All);
        var group = teams.AddGroupChat(setup.Bot, [alex, teams.AddUser(Tenant, "Blake Tester")]);
        var run = await AskAsync(fixture, host, setup, setup.Activities.GroupChatMention(group, alex, "Where is the index built?"));
        await RunningAsync(fixture, host, run);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);

        // Teams does not say who pressed stop: any stop cancels the run.
        teams.StopStreamByUser(teams.Streams[0].Id);
        // The relay learns of the stop from its next update.
        await AppendAsync(fixture, run, new ToolStartedEvent { AgentInstanceId = await RootAsync(fixture, run), ToolInvocationId = Guid.NewGuid(), Name = "read_file", Arguments = "{}" });
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return (await db.AgentRuns.SingleAsync(Ct)).CancellationRequestedAt is not null;
        }, "the run's cancellation", TimeSpan.FromSeconds(20));
        var calls = teams.Calls.Count;
        await CompleteAsync(fixture, run, AgentRunOutcome.Cancelled);
        await DeliveredAsync(fixture, run);

        Assert.Equal(calls, teams.Calls.Count);
        Assert.Equal(TeamsStreamState.StoppedByUser, Assert.Single(teams.Streams).State);
        Assert.Empty(teams.Activities(group.Id));
        Assert.Equal((false, IntegrationRunEnding.Stopped), await ShownAsync(fixture, run));
    }

    [Fact]
    public async Task A_long_run_ends_its_stream_with_a_note_shows_its_current_step_in_a_progress_message_and_deletes_it_after_the_answer()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams, Options with { StreamSwitch = TimeSpan.FromSeconds(1) });
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, host, setup, setup.Activities.PersonalMessage(chat, alex, "Where is the index built?"));
        var root = await RootAsync(fixture, run);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "Looking." },
            new StepCompletedEvent { AgentInstanceId = root, StepNumber = 1, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
            new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = first, Name = "search_code", Arguments = "{}" });

        await teams.WaitUntilAsync(() => teams.Activities(chat.Id).Count == 2);
        var stream = Assert.Single(teams.Streams);
        Assert.Equal((TeamsStreamState.Final, TeamsRelayDelivery.TakingLonger), (stream.State, (string?)stream.Final!["text"]));
        var progress = teams.Activities(chat.Id)[1];
        Assert.Equal(TeamsRelayDelivery.ProgressText + "\n\nSearch code…", progress.Text);
        await AppendAsync(fixture, run, new ToolCompletedEvent { AgentInstanceId = root, ToolInvocationId = first, ResultCount = 1, DurationMilliseconds = 2 },
            new StepCompletedEvent { AgentInstanceId = root, StepNumber = 2, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
            new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = second, Name = "read_file", Arguments = "{}" });
        await teams.WaitUntilAsync(() => teams.Activity(progress.Id)!.Text == TeamsRelayDelivery.ProgressText + "\n\nRead file…");
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 3, Text = "In `Indexer.cs`." });
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var shown = teams.Activities(chat.Id);
        Assert.Equal(3, shown.Count);
        // The answer is a new message, which notifies; the progress message is deleted after it.
        Assert.True(teams.Activity(progress.Id)!.Deleted);
        Assert.Equal("In `Indexer.cs`.", shown[2].Text);
        var calls = teams.Calls.ToList();
        Assert.True(calls.FindLastIndex(x => x.Operation == TeamsOperations.SendActivity) < calls.FindIndex(x => x.Operation == TeamsOperations.DeleteActivity));
        Assert.Contains("AIGeneratedContent", Entity(shown[2].Activity, "https://schema.org/Message")["additionalType"]!.ToJsonString(), StringComparison.Ordinal);
        await using var db = fixture.TenantDb();
        var teamsDelivery = await db.TeamsDeliveries.SingleAsync(Ct);
        Assert.Equal((TeamsDeliveryState.Finished, progress.Id, 1), (teamsDelivery.State, teamsDelivery.ProgressMessageId, teamsDelivery.AnswerMessages));
    }

    [Fact]
    public async Task A_stream_stopped_just_before_the_long_run_switch_cancels_the_run_and_nothing_more_is_sent()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        // The relay takes over a running run's stream that is past the switch and that the user stopped: the note that ends the stream is
        // its first request and learns of the stop.
        var (run, _, chat) = await TakenOverAsync(fixture, teams, async (inbound, setup, chat, run, db) =>
        {
            await RunningAsync(fixture, inbound, run);
            var access = (await inbound.Services.GetRequiredService<TeamsAppTokens>().ForAsync(setup.Installation.AppId, Ct))!;
            var stream = (await inbound.Services.GetRequiredService<TeamsConnector>().StreamAsync(access.Token, teams.ServiceUrl(Tenant), chat.Id, null, null, 1,
                TeamsRelayDelivery.Working, TextFormats.ExtendedMarkdown, Ct))!;
            (db.State, db.StreamId, db.StreamSequence, db.StreamStartedAt) =
                (TeamsDeliveryState.Streaming, stream, 1, DateTimeOffset.UtcNow - Options.StreamSwitch - TimeSpan.FromMinutes(1));
            teams.StopStreamByUser(stream);
        });
        await using var host = await StartRelayAsync(fixture, teams);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return (await db.AgentRuns.SingleAsync(Ct)).CancellationRequestedAt is not null;
        }, "the run's cancellation", TimeSpan.FromSeconds(20));
        var calls = teams.Calls.Count;
        await CompleteAsync(fixture, run, AgentRunOutcome.Cancelled);
        await DeliveredAsync(fixture, run);

        Assert.Equal(calls, teams.Calls.Count);
        Assert.Equal(TeamsRelayDelivery.TakingLonger, (string?)teams.CallsTo(TeamsOperations.SendActivity)[^1].Json?["text"]);
        Assert.Equal(TeamsStreamState.StoppedByUser, Assert.Single(teams.Streams).State);
        Assert.Empty(teams.Activities(chat.Id));
        Assert.Equal((false, IntegrationRunEnding.Stopped), await ShownAsync(fixture, run));
        await using var db = fixture.TenantDb();
        var teamsDelivery = await db.TeamsDeliveries.SingleAsync(Ct);
        Assert.Equal((TeamsDeliveryState.Finished, (string?)null), (teamsDelivery.State, teamsDelivery.ProgressMessageId));
    }

    [Fact]
    public async Task An_answer_over_a_message_is_split_and_an_unsplittable_block_becomes_a_link_to_corfedo_web()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        var options = Options with { MessageBytes = 4 * 1024 };
        await using var host = await StartRelayAsync(fixture, teams, options);
        var (setup, alex) = await SetUpAsync(fixture, host, teams, IntegrationChannelMode.All);
        var team = teams.AddTeam(setup.Bot, [alex], "Platform", "Build");
        var question = setup.Activities.ChannelMention(team.Channel("Build"), alex, "Explain the index");
        var thread = (string)question["conversation"]!["id"]!;
        var run = await AskAsync(fixture, host, setup, question);
        var answer = $"# One\n\n{Words(1500)}\n\n# Two\n\n{Words(1500)}\n\n{new string('x', 3000)}";
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = answer });
        // The stream is open when the run ends, so the answer's first message is its final one.
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var teamsDelivery = await db.TeamsDeliveries.SingleAsync(Ct);
        // The first section ends the stream; the second follows, with the block too long for a message replaced by the link.
        var messages = teams.Activities(thread);
        Assert.Equal((2, Assert.Single(teams.Streams).Id, 2), (messages.Count, messages[0].Id, teamsDelivery.AnswerMessages));
        Assert.Null(teamsDelivery.ProgressMessageId);
        Assert.All(messages, x => Assert.True(Encoding.Unicode.GetByteCount(x.Text!) <= options.MessageBytes));
        Assert.StartsWith("_Requested by Alex Tester, answered with their access._\n\n# One", messages[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("# Two", messages[1].Text, StringComparison.Ordinal);
        Assert.Contains("too long for a Teams message", messages[1].Text, StringComparison.Ordinal);
        Assert.Contains($"/threads/{await ConversationAsync(fixture, run):D})", messages[1].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(messages, x => x.Text!.Contains("xxxx", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_credential_replaced_during_a_streamed_answer_lets_the_answer_complete_with_the_new_one()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, host, setup, setup.Activities.PersonalMessage(chat, alex, "Where?"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);

        // The administrator replaces the secret: the app's announcement reaches the relay's credential, and Entra refuses the old secret.
        const string replacement = "secret-2";
        teams.AddSecret(setup.Bot, replacement);
        await using (var db = fixture.TenantDb())
        {
            var secret = new SecretStorage(db, host.Services.GetRequiredService<SecretEncryption>())
                .AddTenant(fixture.Tenant, TeamsCredentials.Purpose(TeamsCredentialKind.Secret), Encoding.UTF8.GetBytes(replacement));
            var app = await db.TeamsApps.SingleAsync(Ct);
            app.CredentialSecretId = secret;
            var shared = await db.IntegrationApps.SingleAsync(Ct);
            shared.Revision++;
            Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.IntegrationApp, shared.TenantId, shared.AppId, shared.Revision);
            await db.SaveChangesAsync(Ct);
        }
        teams.RemoveSecret(setup.Bot, TeamsSetup.Secret);
        var credentials = host.Services.GetRequiredService<Corfedo.Runtime.Snapshots.SnapshotStore<Guid, TeamsAppCredential>>();
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () => (await credentials.GetAsync(setup.Installation.AppId, Ct))?.Credential?.ClientSecret == replacement,
            "the replaced credential", TimeSpan.FromSeconds(20));

        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = " is built by the indexer." });
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        Assert.Equal("The index is built by the indexer.", (string?)Assert.Single(teams.Streams).Final!["text"]);
        var tokens = teams.CallsTo(TeamsOperations.Token);
        Assert.Contains(replacement, tokens[^1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_429_slows_the_stream_after_its_retry_after_and_a_throttled_final_message_is_sent_again()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, host, setup, setup.Activities.PersonalMessage(chat, alex, "Where?"));
        var root = await RootAsync(fixture, run);
        // The relay reads the run before the first step completes: a snapshot does not tell how a step without committed text ended.
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1 && teams.Streams[0].Informative == TeamsRelayDelivery.Working);
        await InterimAsync(fixture, run, root, 1, "First");
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1 && teams.Streams[0].Informative == "First");
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Throttled(TimeSpan.FromSeconds(1)));

        await InterimAsync(fixture, run, root, 2, "Second");
        await teams.WaitUntilAsync(() => teams.Streams[0].Informative == "Second");
        await InterimAsync(fixture, run, root, 3, "Third");
        await teams.WaitUntilAsync(() => teams.Streams[0].Informative == "Third");
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 4, Text = "Done." });
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Throttled(TimeSpan.FromSeconds(1)));
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        // The throttled update is repeated after Retry-After, and later ones follow at twice the interval.
        var updates = StreamRequests(teams).Select(x => x.ReceivedAt).ToList();
        var gaps = updates.Zip(updates.Skip(1), (first, next) => next - first).ToList();
        var waited = gaps.FindIndex(x => x >= TimeSpan.FromMilliseconds(950));
        Assert.True(waited >= 0);
        Assert.All(gaps.Skip(waited + 1), x => Assert.True(x >= 2 * Options.Interval - TimeSpan.FromMilliseconds(20)));
        // The final message waited for its Retry-After and was sent again.
        var finals = teams.CallsTo(TeamsOperations.SendActivity).Where(x => (string?)x.Json?["type"] == "message").Select(x => x.ReceivedAt).ToList();
        Assert.Equal(2, finals.Count);
        Assert.True(finals[1] - finals[0] >= TimeSpan.FromMilliseconds(950));
        Assert.Equal((TeamsStreamState.Final, "Done."), (teams.Streams[0].State, (string?)teams.Streams[0].Final!["text"]));
    }

    [Fact]
    public async Task A_final_message_rejected_with_its_entities_is_sent_again_without_them()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, host, setup, setup.Activities.PersonalMessage(chat, alex, "Where?"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "Here [it is](cite:c1)." });
        await CiteAsync(fixture, run, 1, "src/Indexer.cs", 1, 2);
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Error(400, "BadArgument", "Error parsing message entity from entities array."));
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var finals = teams.CallsTo(TeamsOperations.SendActivity).Where(x => (string?)x.Json?["type"] == "message").Select(x => x.Json!).ToList();
        Assert.Equal(2, finals.Count);
        Assert.Contains(finals[0]["entities"]!.AsArray(), x => (string?)x!["type"] == "https://schema.org/Message");
        var final = Assert.Single(teams.Streams).Final!;
        Assert.Equal("Here it is [1].", (string?)final["text"]);
        Assert.Equal(["streaminfo"], final["entities"]!.AsArray().Select(x => (string?)x!["type"]));
        Assert.Equal((true, IntegrationRunEnding.Completed), await ShownAsync(fixture, run));
    }

    [Fact]
    public async Task A_takeover_continues_a_known_stream_above_the_sequence_its_holder_may_have_sent()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        var (run, _, chat) = await TakenOverAsync(fixture, teams, async (inbound, setup, chat, run, db) =>
        {
            var access = (await inbound.Services.GetRequiredService<TeamsAppTokens>().ForAsync(setup.Installation.AppId, Ct))!;
            var connector = inbound.Services.GetRequiredService<TeamsConnector>();
            var stream = (await connector.StreamAsync(access.Token, teams.ServiceUrl(Tenant), chat.Id, null, null, 1, TeamsRelayDelivery.Working,
                TextFormats.ExtendedMarkdown, Ct))!;
            // A request after the last commit: the committed sequence lags.
            await connector.StreamAsync(access.Token, teams.ServiceUrl(Tenant), chat.Id, null, stream, 2, "The index",
                TextFormats.ExtendedMarkdown, Ct);
            (db.State, db.StreamId, db.StreamSequence, db.StreamStartedAt) = (TeamsDeliveryState.Streaming, stream, 1, DateTimeOffset.UtcNow);
        });
        await using var host = await StartRelayAsync(fixture, teams);
        await teams.WaitUntilAsync(() => teams.Streams[0].Informative == TeamsRelayDelivery.Working);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(teams.Streams);
        Assert.Equal((TeamsStreamState.Final, 0, "The index is built"), (stream.State, stream.Dropped, (string?)stream.Final!["text"]));
        Assert.True(stream.LastSequence > 2);
        await using var check = fixture.TenantDb();
        var delivery = await check.IntegrationDeliveries.SingleAsync(Ct);
        // A takeover is not a failed attempt.
        Assert.Equal((IntegrationDeliveryState.Delivered, 0), (delivery.State, delivery.Attempts));
        Assert.Equal([stream.Id], teams.Activities(chat.Id).Select(x => x.Id));
    }

    [Fact]
    public async Task A_takeover_of_a_stream_whose_id_is_unknown_continues_in_a_progress_message_when_teams_refuses_a_second_stream()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        var (run, _, chat) = await TakenOverAsync(fixture, teams, async (inbound, setup, chat, run, db) =>
        {
            var access = (await inbound.Services.GetRequiredService<TeamsAppTokens>().ForAsync(setup.Installation.AppId, Ct))!;
            // The previous holder's stream opened, and its answer was lost.
            await inbound.Services.GetRequiredService<TeamsConnector>().StreamAsync(access.Token, teams.ServiceUrl(Tenant), chat.Id, null, null, 1,
                "Working", TextFormats.ExtendedMarkdown, Ct);
            db.State = TeamsDeliveryState.Starting;
        });
        await using var host = await StartRelayAsync(fixture, teams);
        await teams.WaitUntilAsync(() => teams.Activities(chat.Id).Count == 1);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var shown = teams.Activities(chat.Id);
        Assert.Equal(["The index is built"], shown.Where(x => !x.Deleted).Select(x => x.Text));
        Assert.True(shown[0].Deleted);
        Assert.Single(teams.Streams);
    }

    [Fact]
    public async Task A_takeover_of_an_answer_interrupted_between_two_messages_posts_only_the_rest_and_a_progress_message_teams_does_not_delete_shows_the_end()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        var answer = $"# One\n\n{Words(1500)}\n\n# Two\n\n{Words(1500)}";
        string? progressId = null;
        var (run, _, chat) = await TakenOverAsync(fixture, teams, async (inbound, setup, chat, run, db) =>
        {
            var access = (await inbound.Services.GetRequiredService<TeamsAppTokens>().ForAsync(setup.Installation.AppId, Ct))!;
            var connector = inbound.Services.GetRequiredService<TeamsConnector>();
            progressId = await connector.SendAsync(access.Token, teams.ServiceUrl(Tenant), chat.Id, Message(TeamsRelayDelivery.ProgressText), false, Ct);
            await connector.SendAsync(access.Token, teams.ServiceUrl(Tenant), chat.Id, Message($"# One\n\n{Words(1500)}"), false, Ct);
            (db.State, db.ProgressMessageId, db.AnswerMessages) = (TeamsDeliveryState.LongRun, progressId, 1);
        }, answer);
        teams.Inject(TeamsOperations.DeleteActivity, TeamsFault.Error(400, "BadArgument", "Activity cannot be deleted."));
        await using var host = await StartRelayAsync(fixture, teams, Options with { MessageBytes = 4 * 1024 });
        await DeliveredAsync(fixture, run);

        var shown = teams.Activities(chat.Id);
        Assert.Equal(3, shown.Count);
        Assert.Equal((false, TeamsRelayDelivery.Done), (teams.Activity(progressId!)!.Deleted, teams.Activity(progressId!)!.Text));
        Assert.Equal($"# Two\n\n{Words(1500)}", shown[2].Text);
        await using var db = fixture.TenantDb();
        var teamsDelivery = await db.TeamsDeliveries.SingleAsync(Ct);
        Assert.Equal((TeamsDeliveryState.Finished, 2), (teamsDelivery.State, teamsDelivery.AnswerMessages));
    }

    // A finished delivery with no answer message posted is one whose stream was stopped: the run's stored answer was not shown.
    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task A_takeover_of_a_finished_delivery_ends_it_without_teams_calls_answered_only_when_an_answer_message_was_posted(int posted, bool answered)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        var (run, _, _) = await TakenOverAsync(fixture, teams, (_, _, _, _, db) =>
        {
            (db.State, db.AnswerMessages) = (TeamsDeliveryState.Finished, posted);
            return Task.CompletedTask;
        });
        var calls = teams.CallsTo(TeamsOperations.SendActivity).Count;
        await using var host = await StartRelayAsync(fixture, teams);
        await DeliveredAsync(fixture, run);

        Assert.Equal(calls, teams.CallsTo(TeamsOperations.SendActivity).Count);
        Assert.Equal((answered, IntegrationRunEnding.Completed), await ShownAsync(fixture, run));
    }

    [Fact]
    public async Task A_deletion_while_the_answer_streams_ends_the_stream_with_a_note_and_withdraws_the_delivery()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams, relay: RelayPolicy with { FailureBackoff = TimeSpan.FromMinutes(1) });
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, host, setup, setup.Activities.PersonalMessage(chat, alex, "Where?"));
        await RunningAsync(fixture, host, run);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);

        await host.Invoker.InvokeAsync(new DeleteConversationRequest { ConversationId = await ConversationAsync(fixture, run) },
            new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), Ct);
        await EndedAsync(fixture, run, IntegrationDeliveryState.Withdrawn);

        Assert.Equal(TeamsRelayDelivery.DeletedNote, (string?)Assert.Single(teams.Streams).Final!["text"]);
        await using var db = fixture.TenantDb();
        Assert.False(await db.IntegrationSessions.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_refusal_saying_the_agent_left_a_group_chat_records_the_removal_and_sends_nothing_more()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams, IntegrationChannelMode.All);
        var group = teams.AddGroupChat(setup.Bot, [alex]);
        var run = await AskAsync(fixture, host, setup, setup.Activities.GroupChatMention(group, alex, "Where?"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);

        teams.RemoveBot(setup.Bot, group);
        await AppendAsync(fixture, run, new ToolStartedEvent { AgentInstanceId = await RootAsync(fixture, run), ToolInvocationId = Guid.NewGuid(), Name = "read_file", Arguments = "{}" });
        await EndedAsync(fixture, run, IntegrationDeliveryState.Withdrawn);

        // The refused update was the last call: nothing tells a chat the agent left.
        Assert.True(IsStream(teams.CallsTo(TeamsOperations.SendActivity)[^1]));
        await using var db = fixture.TenantDb();
        Assert.NotNull((await db.TeamsConversations.SingleAsync(x => x.ConversationId == group.Id, Ct)).RemovedAt);
    }

    [Fact]
    public async Task A_suspension_ends_the_delivery_without_further_teams_calls()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams, lifetime: new() { StreamRevalidationCadence = TimeSpan.FromMilliseconds(200) });
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, host, setup, setup.Activities.PersonalMessage(chat, alex, "Where?"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);
        var calls = teams.CallsTo(TeamsOperations.SendActivity).Count;

        await SetInstallationStateAsync(fixture, host, setup.Installation, IntegrationInstallationState.Suspended);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = " is built." });

        await EndedAsync(fixture, run, IntegrationDeliveryState.Failed);
        Assert.Equal(calls, teams.CallsTo(TeamsOperations.SendActivity).Count);
        await using var db = fixture.TenantDb();
        Assert.Equal(IntegrationErrorCodes.InstallationInactive, (await db.IntegrationDeliveries.SingleAsync(Ct)).LastErrorCode);
    }

    [Fact]
    public async Task A_failed_run_in_a_channel_thread_tells_the_thread_and_records_why_the_run_failed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams, IntegrationChannelMode.All);
        var team = teams.AddTeam(setup.Bot, [alex], "Platform", "Build");
        var question = setup.Activities.ChannelMention(team.Channel("Build"), alex, "Where?");
        var run = await AskAsync(fixture, host, setup, question);
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);
        await CompleteAsync(fixture, run, AgentRunOutcome.Failed, "provider_authentication");
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(teams.Streams);
        Assert.Equal((string)question["conversation"]!["id"]!, stream.ConversationId);
        Assert.Equal("_Requested by Alex Tester, answered with their access._\n\nSomething went wrong and I couldn't answer. Try asking again.",
            (string?)stream.Final!["text"]);
        await using var db = fixture.TenantDb();
        var delivery = await db.IntegrationDeliveries.SingleAsync(Ct);
        Assert.Equal((false, IntegrationRunEnding.Failed, "provider_authentication"), (delivery.Answered, delivery.RunEnding, delivery.RunFailure));
    }

    [Fact]
    public async Task Entra_refusing_the_apps_credential_fails_the_delivery_with_its_code_and_sends_nothing_more()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, host, setup, setup.Activities.PersonalMessage(chat, alex, "Where?"));
        await RunningAsync(fixture, host, run);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);

        // The secret was deleted in Entra: Teams refuses the token, and Entra refuses the secret for a new one.
        teams.RemoveSecret(setup.Bot, TeamsSetup.Secret);
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Error(401, "", "Authorization has been denied for this request."));
        await AppendAsync(fixture, run, new ToolStartedEvent { AgentInstanceId = await RootAsync(fixture, run), ToolInvocationId = Guid.NewGuid(), Name = "read_file", Arguments = "{}" });
        await EndedAsync(fixture, run, IntegrationDeliveryState.Failed);

        // The refused update was the last call to the conversation: without a token nothing tells it.
        Assert.True(IsStream(teams.CallsTo(TeamsOperations.SendActivity)[^1]));
        Assert.Equal(TeamsRelayDelivery.Working, Assert.Single(teams.Streams).Informative);
        await using var db = fixture.TenantDb();
        var delivery = await db.IntegrationDeliveries.SingleAsync(Ct);
        // It fails at once: repeating cannot succeed.
        Assert.Equal(("AADSTS7000215", 1), (delivery.LastErrorCode, delivery.Attempts));
        Assert.NotNull((await db.AgentRuns.SingleAsync(Ct)).CancellationRequestedAt);
    }

    [Fact]
    public async Task A_copilot_conversation_streams_as_a_personal_chat_and_ends_with_citations_and_the_ai_label()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var copilot = teams.AddGroupChat(setup.Bot, [alex], copilot: true);
        var question = setup.Activities.CopilotMessage(copilot, alex, "Where is the index built?");
        var run = await AskAsync(fixture, host, setup, question);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "It is built [in the indexer](cite:c1)." });
        await CiteAsync(fixture, run, 1, "src/Indexer.cs", 10, 20);
        await teams.WaitUntilAsync(() => teams.Streams.Count == 1);
        Assert.Equal(TeamsRelayDelivery.Working, teams.Streams[0].Informative);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(teams.Streams);
        Assert.Equal((copilot.Id, TeamsStreamState.Final), (stream.ConversationId, stream.State));
        var final = stream.Final!;
        // A Copilot conversation has one member: the answer names nobody.
        Assert.Equal("It is built in the indexer [1].", (string?)final["text"]);
        var message = Entity(final, "https://schema.org/Message");
        Assert.Contains("AIGeneratedContent", message["additionalType"]!.AsArray().Select(x => (string?)x));
        Assert.Equal(1, (int)Assert.Single(message["citation"]!.AsArray())!["position"]!);
        Assert.Equal([stream.Id], teams.Activities(copilot.Id).Select(x => x.Id));
        // Every request is the stream's or its final message, replies to the question and is sent as Markdown, which Copilot shows.
        var requests = teams.CallsTo(TeamsOperations.SendActivity);
        Assert.All(requests, x => Assert.True(IsStream(x) || (string?)x.Json?["type"] == "message"));
        Assert.All(requests, x => Assert.Equal((string?)question["id"], (string?)x.Json?["replyToId"]));
        Assert.All(requests, x => Assert.Equal("markdown", (string?)x.Json?["textFormat"]));
        Assert.Equal((true, IntegrationRunEnding.Completed), await ShownAsync(fixture, run));
    }

    [Fact]
    public async Task A_long_run_in_a_copilot_conversation_shows_its_note_progress_message_and_answer_sent_as_markdown()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams, Options with { StreamSwitch = TimeSpan.FromSeconds(1) });
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var copilot = teams.AddGroupChat(setup.Bot, [alex], copilot: true);
        var question = setup.Activities.CopilotMessage(copilot, alex, "Where is the index built?");
        var run = await AskAsync(fixture, host, setup, question);
        var root = await RootAsync(fixture, run);
        var tool = Guid.NewGuid();
        await AppendAsync(fixture, run, new StepCompletedEvent { AgentInstanceId = root, StepNumber = 1, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
            new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = tool, Name = "search_code", Arguments = "{}" });

        await teams.WaitUntilAsync(() => teams.Activities(copilot.Id).Count == 2);
        var progress = teams.Activities(copilot.Id)[1];
        Assert.Equal(TeamsRelayDelivery.ProgressText + "\n\nSearch code…", progress.Text);
        await AppendAsync(fixture, run, new ToolCompletedEvent { AgentInstanceId = root, ToolInvocationId = tool, ResultCount = 1, DurationMilliseconds = 2 });
        await teams.WaitUntilAsync(() => teams.Activity(progress.Id)!.Text == TeamsRelayDelivery.ProgressText);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 2, Text = "In `Indexer.cs`." });
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        // Copilot shows only what is sent as Markdown: the note and the answer, after which the progress message is deleted.
        var shown = teams.Activities(copilot.Id);
        Assert.Equal([Assert.Single(teams.Streams).Id, progress.Id], shown.Take(2).Select(x => x.Id));
        Assert.Equal((3, TeamsRelayDelivery.TakingLonger), (shown.Count, shown[0].Text));
        Assert.True(shown[1].Deleted);
        Assert.Equal("In `Indexer.cs`.", shown[2].Text);
        var requests = teams.CallsTo(TeamsOperations.SendActivity).Concat(teams.CallsTo(TeamsOperations.UpdateActivity)).ToList();
        Assert.Contains(requests, x => x.Operation == TeamsOperations.UpdateActivity);
        Assert.All(requests, x => Assert.Equal((string?)question["id"], (string?)x.Json?["replyToId"]));
        Assert.All(requests, x => Assert.Equal("markdown", (string?)x.Json?["textFormat"]));
        Assert.Equal((true, IntegrationRunEnding.Completed), await ShownAsync(fixture, run));
    }

    [Fact]
    public async Task An_unchanged_informative_update_is_sent_again_after_the_repeat_interval()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await StartRelayAsync(fixture, teams, Options with { StreamRepeat = TimeSpan.FromMilliseconds(600) });
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var copilot = teams.AddGroupChat(setup.Bot, [alex], copilot: true);
        var run = await AskAsync(fixture, host, setup, setup.Activities.CopilotMessage(copilot, alex, "Where is the index built?"));
        await teams.WaitUntilAsync(() => StreamRequests(teams).Count >= 4);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var updates = StreamRequests(teams);
        Assert.All(updates, x => Assert.Equal(TeamsRelayDelivery.Working, (string?)x.Json?["text"]));
        var times = updates.Select(x => x.ReceivedAt).ToList();
        Assert.All(times.Zip(times.Skip(1)), x => Assert.True(x.Second - x.First >= TimeSpan.FromMilliseconds(580)));
        Assert.Equal(0, Assert.Single(teams.Streams).Dropped);
    }

    // The relay with the inbound processing it requires; the AI API's journal is read every 50 ms.
    internal static Task<IntegrationHosts> StartRelayAsync(IdentityFixture fixture, TeamsFake teams, TeamsRelayOptions? options = null,
        IntegrationRelayOptions? relay = null, Corfedo.Contracts.Execution.InvocationLifetimeOptions? lifetime = null)
    {
        var values = ProfileHost.Values(new Corfedo.Ai.Journal.RunJournalOptions { Poll = TimeSpan.FromMilliseconds(50) });
        var slice = ProfileHost.Values(options ?? Options);
        foreach (var (key, value) in ProfileHost.Values(relay ?? RelayPolicy)) slice[key] = value;
        if (lifetime is not null)
            foreach (var (key, value) in ProfileHost.Values(lifetime)) values[key] = slice[key] = value;
        return IntegrationHosts.StartAsync(fixture, teams, values, components: root => root.Requires<TeamsRelay>(), sliceConfiguration: slice);
    }

    internal static async Task<(TeamsSetup Setup, TeamsUser Alex)> SetUpAsync(IdentityFixture fixture, IntegrationHosts host, TeamsFake teams,
        IntegrationChannelMode mode = IntegrationChannelMode.Off, bool personalChatThreads = false)
    {
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture), mode, personalChatThreads: personalChatThreads);
        var alex = teams.AddUser(Tenant, "Alex Tester");
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);
        return (setup, alex);
    }

    // Processes a question and returns its run.
    internal static async Task<Guid> AskAsync(IdentityFixture fixture, IHost host, TeamsSetup setup, JsonObject activity)
    {
        var message = await setup.ReceivedAsync(activity);
        await host.ProcessAsync(message);
        await using var db = fixture.TenantDb();
        return await db.IntegrationDeliveries.Where(x => x.InboundId == message.InboundId).Select(x => x.RunId).SingleAsync(Ct);
    }

    // A personal chat question whose run wrote "The index is built", or the given answer, and completed, and whose delivery another relay
    // held: the test sends what that relay showed and records its state, and its lease expired.
    private static async Task<(Guid Run, TeamsSetup Setup, TeamsFakeConversation Chat)> TakenOverAsync(IdentityFixture fixture, TeamsFake teams,
        Func<IntegrationHosts, TeamsSetup, TeamsFakeConversation, Guid, TeamsDelivery, Task> shown, string answer = "The index is built")
    {
        await using var inbound = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, inbound, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var run = await AskAsync(fixture, inbound, setup, setup.Activities.PersonalMessage(chat, alex, "Where?"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = answer });
        if (answer != "The index is built") await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await ExpiredLeaseAsync(inbound, run);
        await using var db = fixture.TenantDb();
        var delivery = await db.TeamsDeliveries.SingleAsync(Ct);
        await shown(inbound, setup, chat, run, delivery);
        await db.SaveChangesAsync(Ct);
        if (delivery.State == TeamsDeliveryState.Finished) await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        return (run, setup, chat);
    }

    private static Microsoft.Teams.Apps.MessageActivityInput Message(string text) =>
        new Microsoft.Teams.Apps.MessageActivityInput().WithText(text, Microsoft.Teams.Apps.TextFormats.ExtendedMarkdown);

    internal static async Task<Guid> ConversationAsync(IdentityFixture fixture, Guid run)
    {
        await using var db = fixture.TenantDb();
        return await db.AgentRuns.Where(x => x.Id == run).Select(x => x.ConversationId).SingleAsync(Ct);
    }

    internal static bool IsStream(TeamsApiCall call) =>
        call.Json?["entities"]?.AsArray().Any(x => (string?)x?["type"] == "streaminfo" && (string?)x["streamType"] != "final") == true;

    // A step's text, after which the run continues with a tool call.
    private static Task InterimAsync(IdentityFixture fixture, Guid run, Guid root, int step, string text) =>
        AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = step, Text = text },
            new StepCompletedEvent { AgentInstanceId = root, StepNumber = step, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 });

    private static List<TeamsApiCall> StreamRequests(TeamsFake teams) => [.. teams.CallsTo(TeamsOperations.SendActivity).Where(IsStream)];

    internal static JsonObject Entity(JsonObject activity, string type) =>
        activity["entities"]!.AsArray().OfType<JsonObject>().Single(x => (string?)x["type"] == type);
}
