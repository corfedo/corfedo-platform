using Corfedo.Channel.Integrations.Inbound.Processing;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Channel.Integrations.Slack.Relay;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Work;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;

namespace Corfedo.Channel.Integrations.Tests.Slack.Relay;

/// <summary>
/// The Slack relay in the integrations role, with Gateway and AI API in process, Slack as its fake and the run's journal written by the test
/// in place of an executor.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SlackRelayTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SlackRelayOptions Options = new()
    {
        Append = TimeSpan.FromMilliseconds(300), Status = TimeSpan.FromMilliseconds(100), Update = TimeSpan.FromMilliseconds(100), StatusRefresh = TimeSpan.FromMinutes(1)
    };

    [Fact]
    public async Task Text_and_tool_calls_stream_at_most_once_per_interval_and_the_stopped_stream_shows_the_answer_with_earlier_steps_under_their_tasks()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?\nDetails", "1.0"));
        await slack.WaitUntilAsync(() => slack.FindSession("D0ADA", "1.0") is not null);

        var root = await RootAsync(fixture, run);
        var tool = Guid.NewGuid();
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "Looking" });
        for (var i = 0; i < 5; i++) await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "." });
        await AppendAsync(fixture, run, new StepCompletedEvent { AgentInstanceId = root, StepNumber = 1, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
            new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = tool, Name = "search_code", Arguments = "{}" });
        await AppendAsync(fixture, run, new ToolCompletedEvent { AgentInstanceId = root, ToolInvocationId = tool, ResultCount = 3, DurationMilliseconds = 4 });
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 2, Text = "In `Indexer.cs`." });
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(slack.Streams);
        Assert.Equal(("D0ADA", "1.0", "U0ADA", SlackStreamState.Stopped), (stream.Channel, stream.ThreadTs, stream.RecipientUserId, stream.State));
        // The stream stops as far as it got; the answer replaces it.
        Assert.StartsWith("Looking", stream.Text, StringComparison.Ordinal);
        // Appends follow each other at least the append interval apart.
        var appends = slack.CallsTo("chat.startStream").Concat(slack.CallsTo("chat.appendStream")).Select(x => x.ReceivedAt).ToList();
        Assert.All(appends.Zip(appends.Skip(1)), x => Assert.True(x.Second - x.First >= Options.Append - TimeSpan.FromMilliseconds(20)));
        Assert.True(appends.Count < 8);
        var session = slack.FindSession("D0ADA", "1.0")!;
        Assert.Equal(("active", "Where is the index built?", "U0ADA"), (session.Status, session.Title, session.InitiatorUserId));
        Assert.Empty(slack.CallsTo("agents.sessions.rename"));
        // The stored answer is the last step's text: the stopped stream is replaced by the plan, the first step's text under its tool call,
        // and the answer.
        var answer = Assert.Single(slack.Messages);
        Assert.Equal((stream.Ts, 1, "In `Indexer.cs`."), (answer.Ts, answer.Updates, Markdown(answer)));
        Assert.Equal(["plan", "markdown"], answer.Blocks!.AsArray().Select(x => x!["type"]!.GetValue<string>()));
        var task = answer.Blocks[0]!["tasks"]!.AsArray().Single()!;
        Assert.Equal((tool.ToString("N"), "Search code", "complete", "Looking....."), (task["task_id"]!.GetValue<string>(), task["title"]!.GetValue<string>(),
            task["status"]!.GetValue<string>(),
            task["details"]!["elements"]![0]!["elements"]![0]!["text"]!.GetValue<string>()));
        await using var db = fixture.TenantDb();
        var delivery = await db.SlackDeliveries.SingleAsync(Ct);
        Assert.Equal((SlackDeliveryState.Stopped, SlackSessionState.Active, (string?)null), (delivery.State, delivery.SessionStatus, delivery.Title));
        Assert.False(await db.IntegrationSessions.AnyAsync(Ct));
        Assert.Equal((true, IntegrationRunEnding.Completed), await ShownAsync(fixture, run));
    }

    [Fact]
    public async Task A_rate_limited_append_waits_for_retry_after_and_doubles_the_interval()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "First" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);
        slack.Inject("chat.appendStream", SlackFault.RateLimited(TimeSpan.FromSeconds(1)));

        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = " second" });
        await slack.WaitUntilAsync(() => slack.CallsTo("chat.appendStream").Count == 2);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = " third" });
        await slack.WaitUntilAsync(() => slack.CallsTo("chat.appendStream").Count == 3);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var appends = slack.CallsTo("chat.appendStream").Select(x => x.ReceivedAt).ToList();
        Assert.True(appends[1] - appends[0] >= TimeSpan.FromMilliseconds(950));
        Assert.True(appends[2] - appends[1] >= 2 * Options.Append - TimeSpan.FromMilliseconds(20));
        Assert.Equal("First second third", Assert.Single(slack.Streams).Text);
    }

    [Fact]
    public async Task An_append_without_a_response_switches_to_a_progress_message_and_the_answer_is_posted_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);
        slack.Inject("chat.appendStream", SlackFault.DropResponse);

        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = " is built by the indexer." });
        await slack.WaitUntilAsync(() => slack.Messages.Count == 1);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = " Really." });
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(slack.Streams);
        Assert.Equal(SlackStreamState.Stopped, stream.State);
        Assert.EndsWith(SlackRelayDelivery.ContinuesBelow, stream.Text);
        Assert.Single(slack.CallsTo("chat.appendStream"));
        Assert.Equal(2, slack.Messages.Count);
        Assert.Equal(SlackRelayDelivery.ProgressText, slack.CallsTo("chat.postMessage")[0].Argument("text"));
        Assert.Equal("Done. The answer is below.", Markdown(slack.Messages[0]));
        Assert.Equal("The index is built by the indexer. Really.", Markdown(slack.Messages[1]));
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);
        await using var db = fixture.TenantDb();
        Assert.Equal(SlackDeliveryState.Progress, (await db.SlackDeliveries.SingleAsync(Ct)).State);
        Assert.Equal((true, IntegrationRunEnding.Completed), await ShownAsync(fixture, run));
    }

    [Fact]
    public async Task An_answer_the_link_rules_leave_empty_gets_its_outcome()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "[cite:c1]" });
        await CompleteAsync(fixture, run, AgentRunOutcome.Failed, "provider_authentication");
        await DeliveredAsync(fixture, run);

        Assert.Empty(slack.Streams);
        Assert.Equal("Something went wrong and I couldn't answer. Try asking again.", Markdown(Assert.Single(slack.Messages)));
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);
        Assert.Equal((false, IntegrationRunEnding.Failed), await ShownAsync(fixture, run));
        // The delivery records why the run failed, which delivery health shows.
        await using var db = fixture.TenantDb();
        Assert.Equal("provider_authentication", (await db.IntegrationDeliveries.SingleAsync(x => x.RunId == run, Ct)).RunFailure);
    }

    // A delivered end records what the reader was shown: whether answer text was delivered, and how the run ended as the closing text says.
    [Theory]
    [InlineData(AgentRunOutcome.Completed, null, false, IntegrationRunEnding.Completed, "I finished without an answer to show.")]
    [InlineData(AgentRunOutcome.Cancelled, "Partial", true, IntegrationRunEnding.Stopped, "Partial\n\n_Stopped before the answer was complete._")]
    [InlineData(AgentRunOutcome.Cancelled, null, false, IntegrationRunEnding.Stopped, "Stopped before I could answer.")]
    [InlineData(AgentRunOutcome.LimitReached, null, false, IntegrationRunEnding.LimitReached, "I stopped because a limit was reached before I could answer.")]
    [InlineData(AgentRunOutcome.CostCapReached, "Partial", true, IntegrationRunEnding.LimitReached, "Partial\n\n_I stopped because a limit was reached._")]
    [InlineData(AgentRunOutcome.Failed, "Partial", true, IntegrationRunEnding.Failed, "Partial\n\n_Something went wrong before the answer was complete._")]
    public async Task A_delivered_end_records_whether_answer_text_was_shown_and_how_the_run_ended(AgentRunOutcome outcome, string? text, bool answered,
        IntegrationRunEnding ending, string shown)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        if (text is not null)
        {
            await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = text });
            await slack.WaitUntilAsync(() => slack.Streams.Count == 1);
        }
        await CompleteAsync(fixture, run, outcome);
        await DeliveredAsync(fixture, run);

        Assert.Equal(shown, text is null ? Markdown(Assert.Single(slack.Messages)) : Assert.Single(slack.Streams).Text);
        Assert.Equal((answered, ending), await ShownAsync(fixture, run));
    }

    [Fact]
    public async Task A_takeover_after_an_expired_lease_stops_the_known_stream_and_starts_again_from_a_snapshot()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        Guid run;
        IntegrationInstallation installation;
        // Another relay started a stream, then its lease expired.
        using (var inbound = await StartInboundAsync(fixture, slack))
        {
            installation = await SetUpAsync(fixture, inbound, slack);
            run = await RequestAsync(fixture, inbound, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
            await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index is built" });
            var web = inbound.Services.GetRequiredService<SlackWebApi>();
            await web.SetSessionStatusAsync(Token, "D0ADA", "1.0", SlackSessionStatus.Processing, "Where?", "U0ADA", Ct);
            var ts = await web.StartStreamAsync(Token, "D0ADA", "1.0", "U0ADA", installation.ExternalWorkspaceId, new() { Markdown = "The index" }, Ct);
            await ExpiredLeaseAsync(inbound, run);
            await using var db = fixture.TenantDb();
            var slackDelivery = await db.SlackDeliveries.SingleAsync(Ct);
            (slackDelivery.State, slackDelivery.StreamTimestamp, slackDelivery.StreamStartedAt, slackDelivery.StreamedCharacters, slackDelivery.SessionStatus,
                slackDelivery.SessionStatusAt, slackDelivery.Title) = (SlackDeliveryState.Streaming, ts, DateTimeOffset.UtcNow, 9, SlackSessionState.Processing,
                DateTimeOffset.UtcNow, null);
            await db.SaveChangesAsync(Ct);
        }

        using var host = await StartRelayAsync(fixture, slack);
        await slack.WaitUntilAsync(() => slack.Streams.Count == 2);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var streams = slack.Streams.OrderBy(x => x.Ts).ToList();
        Assert.Equal(("The index\n\n" + SlackRelayDelivery.Interrupted, SlackStreamState.Stopped), (streams[0].Text, streams[0].State));
        Assert.Equal(0, streams[0].Appends);
        Assert.Equal(("The index is built", SlackStreamState.Stopped), (streams[1].Text, streams[1].State));
        await using var check = fixture.TenantDb();
        var taken = await check.IntegrationDeliveries.SingleAsync(Ct);
        Assert.Equal((IntegrationDeliveryState.Delivered, 2L), (taken.State, (await DeliveryLeaseAsync(host, run)).Epoch));
        // A takeover is not a failed attempt.
        Assert.Equal((0, (string?)null, (DateTimeOffset?)null), (taken.Attempts, taken.LastErrorCode, taken.LastFailedAt));
        Assert.Equal(streams[1].Ts, (await check.SlackDeliveries.SingleAsync(Ct)).StreamTimestamp);
    }

    // A holder whose lease was taken over commits, records and ends nothing; the new holder's commits apply.
    [Fact]
    public async Task A_holder_whose_lease_was_taken_over_changes_nothing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartInboundAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        var leases = host.Services.GetRequiredService<LeaseOperations>();
        var source = IntegrationDeliveryLeases.Source;
        var first = (await leases.ClaimAsync(source, run, Ct, OwnerId.New()))!.Lease;
        await ExpireDeliveryAsync(host, run);
        var second = (await leases.ClaimAsync(source, run, Ct, OwnerId.New()))!.Lease;
        Assert.Equal((1L, 2L), (first.Epoch, second.Epoch));

        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var session = new IntegrationSessionKey { TenantId = fixture.Tenant, InstallationId = installation.InstallationId, ChannelId = "D0ADA", ThreadId = "1.0" };
        CommitSlackDelivery Commit(Lease<Guid> lease) => new()
        {
            TenantId = fixture.Tenant, Lease = lease, Cursor = 99, StreamedCharacters = 7,
            Progress = new()
            {
                State = SlackDeliveryState.Stopped, StreamTimestamp = "2.0", StreamStartedAt = DateTimeOffset.UtcNow, AnswerMessages = 3,
                SessionStatus = SlackSessionState.Active
            }
        };
        Assert.Equal(DeliveryHold.Lost, await invoker.InvokeSystemAsync(Commit(first), Ct));
        Assert.Equal(DeliveryHold.Lost, await invoker.InvokeSystemAsync(new RecordDeliveryFailure
            { TenantId = fixture.Tenant, Lease = first, ErrorCode = "ratelimited", Backoff = TimeSpan.Zero }, Ct));
        Assert.False(await invoker.InvokeSystemAsync(new EndDelivery
            { Session = session, InboundId = Guid.NewGuid(), Lease = first, Ending = IntegrationRunEnding.Completed }, Ct));
        Assert.False(await invoker.InvokeSystemAsync(new EndWithdrawnDelivery { Session = session, InboundId = Guid.NewGuid(), Lease = first }, Ct));
        await using (var db = fixture.TenantDb())
        {
            var delivery = await db.IntegrationDeliveries.SingleAsync(Ct);
            Assert.Equal((IntegrationDeliveryState.Open, 0, (string?)null), (delivery.State, delivery.Attempts, delivery.LastErrorCode));
            Assert.NotEqual(99, delivery.Cursor);
            Assert.Equal((SlackDeliveryState.Pending, 0), ((await db.SlackDeliveries.SingleAsync(Ct)).State, (await db.SlackDeliveries.SingleAsync(Ct)).StreamedCharacters));
        }

        Assert.Equal(DeliveryHold.Held, await invoker.InvokeSystemAsync(Commit(second), Ct));
        await using var check = fixture.TenantDb();
        Assert.Equal(99, (await check.IntegrationDeliveries.SingleAsync(Ct)).Cursor);
        Assert.Equal((SlackDeliveryState.Stopped, 7, 3), ((await check.SlackDeliveries.SingleAsync(Ct)).State,
            (await check.SlackDeliveries.SingleAsync(Ct)).StreamedCharacters, (await check.SlackDeliveries.SingleAsync(Ct)).AnswerMessages));
    }

    [Fact]
    public async Task A_long_stream_switches_to_a_progress_message_updated_with_its_plan_and_ends_with_the_answer()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, Options with { StreamSwitchCharacters = 100 });
        var installation = await SetUpAsync(fixture, host, slack, answerIn: ["C0GEN"]);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.AppMention("C0GEN", "U0ADA", "<@U0BOT> where?", "1.0"));
        var root = await RootAsync(fixture, run);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        // In channels the stream starts at once, naming the requester; tool calls written after its snapshot reach it as events.
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);
        await AppendAsync(fixture, run, new StepCompletedEvent { AgentInstanceId = root, StepNumber = 1, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
            new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = first, Name = "search_code", Arguments = "{}" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1 && slack.Streams[0].Chunks.OfType<JsonObject>().Any(x => x["type"]?.GetValue<string>() == "task_update"));

        // The stream would pass its character limit: it ends with its open task closed, and a progress message follows.
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 2, Text = "The answer is long enough to pass the limit." });
        await slack.WaitUntilAsync(() => slack.Messages.Count == 1);
        await AppendAsync(fixture, run, new ToolCompletedEvent { AgentInstanceId = root, ToolInvocationId = first, DurationMilliseconds = 1 },
            new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = second, Name = "read_file", Arguments = "{}" });
        await slack.WaitUntilAsync(() => slack.Messages[0].Updates >= 1);
        await AppendAsync(fixture, run, new ToolCompletedEvent { AgentInstanceId = root, ToolInvocationId = second, ErrorCode = "not_found", DurationMilliseconds = 1 });
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(slack.Streams);
        Assert.Equal(("Requested by <@U0ADA>, answered with <@U0ADA>'s access.\n\n\n\n" + SlackRelayDelivery.ContinuesBelow, SlackStreamState.Stopped),
            (stream.Text, stream.State));
        var closed = stream.Chunks.OfType<JsonObject>().Last(x => x["type"]?.GetValue<string>() == "task_update");
        Assert.Equal(("complete", SlackRelayDelivery.ContinuesBelow), (closed["status"]!.GetValue<string>(), closed["details"]!.GetValue<string>()));
        Assert.Equal(2, slack.Messages.Count);
        var plan = Plan(slack.Messages[0]);
        Assert.Equal([("Search code", "complete"), ("Read file", "error")], plan);
        Assert.Equal("The answer is long enough to pass the limit.", Markdown(slack.Messages[1]));
        Assert.Equal("active", slack.FindSession("C0GEN", "1.0")!.Status);
        Assert.Contains(slack.CallsTo("chat.stopStream"), x => x.Argument("session_status") == "processing");
    }

    [Fact]
    public async Task A_stop_by_the_requester_ends_the_stream_as_cancelled_with_the_session_active()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);

        await host.ProcessAsync(Received(installation,
            SlackPayloads.AgentSessionStopped("D0ADA", "1.0", "U0ADA", slack.Streams[0].Ts)));
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(slack.Streams);
        Assert.Equal(("The index\n\n_Stopped before the answer was complete._", SlackStreamState.Stopped), (stream.Text, stream.State));
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);
        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Cancelled, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.Equal((true, IntegrationRunEnding.Stopped), await ShownAsync(fixture, run));
    }

    [Fact]
    public async Task The_next_request_of_a_thread_starts_after_the_delivery_ends_and_the_thread_keeps_the_first_questions_title()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var first = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        var reply = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "And the shards?", "2.0", threadTs: "1.0"));
        await host.ProcessAsync(reply);
        await using (var db = fixture.TenantDb()) Assert.Equal(1, await db.AgentRuns.CountAsync(Ct));

        await CompleteAsync(fixture, first, AgentRunOutcome.Failed);
        await DeliveredAsync(fixture, first);
        // The session moved to the waiting request, which the integrations process takes.
        Assert.Equal(["Something went wrong and I couldn't answer. Try asking again."], slack.Messages.Select(Markdown));
        await RunsAsync(fixture, 2);
        Guid second;
        await using (var db = fixture.TenantDb())
            second = (await db.AgentRuns.OrderByDescending(x => x.CreatedAt).FirstAsync(Ct)).Id;
        Assert.NotEqual(first, second);
        await CompleteAsync(fixture, second, AgentRunOutcome.Cancelled);
        await DeliveredAsync(fixture, second);

        Assert.Equal("Stopped before I could answer.", Markdown(slack.Messages[^1]));
        // The reply's status leaves the title its thread's first question gave the session.
        Assert.Equal("Where is the index built?", slack.FindSession("D0ADA", "1.0")!.Title);
        Assert.Empty(slack.CallsTo("agents.sessions.rename"));
    }

    [Fact]
    public async Task A_delivery_that_keeps_failing_backs_off_then_fails_with_a_message_cancels_its_run_and_hands_its_thread_on_once_the_run_ended()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, relay: RelayPolicy with { FailureBackoff = TimeSpan.FromMilliseconds(300), MaximumFailures = 3 });
        var installation = await SetUpAsync(fixture, host, slack);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();
        // Each attempt's first call stays rate limited through its retries, three attempts in a row.
        slack.Inject("agents.sessions.setStatus", SlackFault.RateLimited(TimeSpan.Zero), times: 15);
        var first = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        // An executor runs the root agent, so a cancellation waits for it.
        await RunningAsync(fixture, host, first);
        var reply = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "And the shards?", "2.0", threadTs: "1.0"));
        await host.ProcessAsync(reply);

        await EndedAsync(fixture, first, IntegrationDeliveryState.Failed);
        await using (var db = fixture.TenantDb())
        {
            var delivery = await db.IntegrationDeliveries.SingleAsync(x => x.RunId == first, Ct);
            Assert.Equal((3, "ratelimited"), (delivery.Attempts, delivery.LastErrorCode));
            // Its lease ended with nothing due.
            var lease = await DeliveryLeaseAsync(host, first);
            Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), (lease.ExpiresAt, lease.DueAt));
            Assert.NotNull(delivery.LastFailedAt);
        }
        // The next attempt waits the backoff, doubled after the second failure.
        var calls = slack.CallsTo("agents.sessions.setStatus").Select(x => x.ReceivedAt).ToList();
        Assert.Equal(16, calls.Count);
        Assert.True(calls[5] - calls[4] >= TimeSpan.FromMilliseconds(280));
        Assert.True(calls[10] - calls[9] >= TimeSpan.FromMilliseconds(580));
        Assert.Equal([SlackRelayDelivery.Undelivered], slack.Messages.Select(Markdown));
        // The undelivered status created the session, named by the question.
        var session = slack.FindSession("D0ADA", "1.0")!;
        Assert.Equal(("active", "Where is the index built?", (string?)null), (session.Status, session.Title, session.InitiatorUserId));

        // The run was asked to stop; until it ends, the waiting request still waits.
        await using (var db = fixture.TenantDb())
            Assert.NotNull((await db.AgentRuns.SingleAsync(x => x.Id == first, Ct)).CancellationRequestedAt);
        await host.ProcessAsync(reply);
        await using (var db = fixture.TenantDb()) Assert.Equal(1, await db.AgentRuns.CountAsync(Ct));

        // Once the run ended, the relay moves the session to the waiting request.
        await CompleteAsync(fixture, first, AgentRunOutcome.Cancelled);
        await RunsAsync(fixture, 2);
    }

    // A disabled app's delivery makes no further Slack calls and fails; the revocation event cancels its run.
    [Fact]
    public async Task A_delivery_whose_app_is_disabled_fails_without_further_slack_calls()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);
        var calls = slack.Calls.Count;

        await SetAppStateAsync(fixture, host, installation, IntegrationAppState.Disabled);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = " is built by the indexer." });

        await EndedAsync(fixture, run, IntegrationDeliveryState.Failed);
        Assert.Equal(calls, slack.Calls.Count);
        await using var check = fixture.TenantDb();
        Assert.Equal(IntegrationErrorCodes.InstallationInactive, (await check.IntegrationDeliveries.SingleAsync(Ct)).LastErrorCode);
    }

    // A watch of a run with nothing to send ends at its next revalidation once the installation is suspended, and makes no Slack call.
    [Fact]
    public async Task A_suspension_ends_a_quiet_delivery_at_the_watchs_revalidation_without_slack_calls()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, lifetime: new() { StreamRevalidationCadence = TimeSpan.FromMilliseconds(200) });
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);
        var calls = slack.Calls.Count;

        await SetInstallationStateAsync(fixture, host, installation, IntegrationInstallationState.Suspended);

        await EndedAsync(fixture, run, IntegrationDeliveryState.Failed);
        Assert.Equal(calls, slack.Calls.Count);
        await using var check = fixture.TenantDb();
        Assert.Equal(IntegrationErrorCodes.InstallationInactive, (await check.IntegrationDeliveries.SingleAsync(Ct)).LastErrorCode);
    }

    [Fact]
    public async Task A_refusal_that_cannot_succeed_when_repeated_fails_the_delivery_at_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        slack.Inject("agents.sessions.setStatus", SlackFault.Error("channel_not_found"));
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));

        await EndedAsync(fixture, run, IntegrationDeliveryState.Failed);
        await using var db = fixture.TenantDb();
        var delivery = await db.IntegrationDeliveries.SingleAsync(Ct);
        Assert.Equal((1, "channel_not_found"), (delivery.Attempts, delivery.LastErrorCode));
        // A failed delivery showed no answer to record.
        Assert.Equal(((bool?)null, (IntegrationRunEnding?)null), (delivery.Answered, delivery.RunEnding));
        Assert.Equal(2, slack.CallsTo("agents.sessions.setStatus").Count);
        Assert.Equal([SlackRelayDelivery.Undelivered], slack.Messages.Select(Markdown));
    }

    // Administrators see each question's status with the delivery's failure reason, newest first, as ingress recorded them.
    [Fact]
    public async Task Delivery_health_shows_a_failed_delivery_with_its_reason_an_open_one_and_a_question_waiting_for_its_thread()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        slack.Inject("agents.sessions.setStatus", SlackFault.Error("channel_not_found"));
        var failedRequest = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await RecordAsync(fixture, installation, failedRequest);
        await host.ProcessAsync(failedRequest);
        var failed = await RunOfAsync(fixture, failedRequest);
        await EndedAsync(fixture, failed, IntegrationDeliveryState.Failed);
        var openRequest = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "And the shards?", "2.0"));
        await RecordAsync(fixture, installation, openRequest);
        await host.ProcessAsync(openRequest);
        var open = await RunOfAsync(fixture, openRequest);
        var waiting = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "And then?", "3.0", threadTs: "2.0"));
        await RecordAsync(fixture, installation, waiting);
        await host.ProcessAsync(waiting);

        var health = await host.Invoker.InvokeAsync(
            new GetIntegrationDeliveryHealthRequest { InstallationId = installation.InstallationId }, new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), Ct);
        Assert.Null(health.Socket);
        Assert.Equal([
                (waiting.InboundId, IntegrationQuestionStatus.Waiting, (IntegrationQuestionReason?)null, 0, (string?)null),
                (openRequest.InboundId, IntegrationQuestionStatus.Answering, null, 0, null),
                (failedRequest.InboundId, IntegrationQuestionStatus.NotAnswered, IntegrationQuestionReason.DeliveryFailed, 1, "channel_not_found")
            ], health.Questions.Select(x => (x.InboundId, x.Status, x.Reason, x.Attempts, x.ErrorCode)));
        Assert.Equal(health.Questions[0].ReceivedAt, health.LastEventAt);
    }

    [Fact]
    public async Task A_streamed_answer_shows_tool_calls_in_its_plan_citations_as_labels_and_its_sources_below()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the retry?", "1.0"));
        await slack.WaitUntilAsync(() => slack.FindSession("D0ADA", "1.0") is not null);
        var root = await RootAsync(fixture, run);
        var tool = Guid.NewGuid();
        await AppendAsync(fixture, run, new StepCompletedEvent { AgentInstanceId = root, StepNumber = 1, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
            new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = tool, Name = "read_file", Arguments = "{}" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);
        await AppendAsync(fixture, run, new ToolCompletedEvent { AgentInstanceId = root, ToolInvocationId = tool, ResultCount = 1, DurationMilliseconds = 2 });
        // A citation still being written is held back; the text before it streams.
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 2, Text = "The loop [is here](cite:c1:4-" });
        await slack.WaitUntilAsync(() => slack.Streams[0].Text.Contains("The loop", StringComparison.Ordinal));
        Assert.DoesNotContain("[", slack.Streams[0].Text, StringComparison.Ordinal);
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 2, Text = "9) and [web](https://example.com/x) [cite:c1]." });
        await CiteAsync(fixture, run, 1, "src/Retry.cs", 4, 9);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(slack.Streams);
        Assert.Equal(("plan", "The loop is here and [web](https://example.com/x)."), (stream.TaskDisplayMode, stream.Text));
        var chunks = stream.Chunks.OfType<JsonObject>().Select(x => x["type"]!.GetValue<string>()).ToList();
        Assert.Equal(["plan_update", "task_update"], chunks.Where(x => x != "markdown_text").Take(2));
        var conversation = await ConversationAsync(fixture, run);
        var source = Assert.Single(Citations(stream.StopBlocks));
        Assert.Equal((1, "Retry.cs:4–9"), (source.Item1, source.Item2));
        Assert.StartsWith($"/threads/{conversation:D}?preview=source.", new Uri(source.Item3).PathAndQuery, StringComparison.Ordinal);
        Assert.Empty(slack.Messages);
    }

    [Fact]
    public async Task A_takeover_of_a_stopped_stream_whose_answer_needs_more_messages_makes_it_their_summary_with_the_steps_notes()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        Guid run, tool = Guid.NewGuid();
        string ts;
        // Another relay streamed the first step's text, the run ended and the relay committed that the answer replaces the stream, then its
        // lease expired.
        using (var inbound = await StartInboundAsync(fixture, slack))
        {
            var installation = await SetUpAsync(fixture, inbound, slack);
            run = await RequestAsync(fixture, inbound, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Explain the retries", "1.0"));
            var root = await RootAsync(fixture, run);
            await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "Let me read the retry loop." },
                new StepCompletedEvent { AgentInstanceId = root, StepNumber = 1, Finish = AgentStepFinish.ToolCalls, ToolCallCount = 1 },
                new ToolStartedEvent { AgentInstanceId = root, ToolInvocationId = tool, Name = "read_file", Arguments = "{}" },
                new ToolCompletedEvent { AgentInstanceId = root, ToolInvocationId = tool, ResultCount = 1, DurationMilliseconds = 2 });
            await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 2, Text = "## One\n\n" + Words(2_000) + "\n\n## Two\n\n" + Words(2_000) });
            await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
            var web = inbound.Services.GetRequiredService<SlackWebApi>();
            await web.SetSessionStatusAsync(Token, "D0ADA", "1.0", SlackSessionStatus.Processing, "Explain the retries", "U0ADA", Ct);
            ts = await web.StartStreamAsync(Token, "D0ADA", "1.0", "U0ADA", installation.ExternalWorkspaceId, new() { Markdown = "Let me read" }, Ct);
            await ExpiredLeaseAsync(inbound, run);
            await using var db = fixture.TenantDb();
            var slackDelivery = await db.SlackDeliveries.SingleAsync(Ct);
            (slackDelivery.State, slackDelivery.StreamTimestamp, slackDelivery.StreamStartedAt, slackDelivery.SessionStatus, slackDelivery.SessionStatusAt,
                slackDelivery.Title) = (SlackDeliveryState.Stopped, ts, DateTimeOffset.UtcNow, SlackSessionState.Processing, DateTimeOffset.UtcNow, null);
            await db.SaveChangesAsync(Ct);
        }

        using var host = await StartRelayAsync(fixture, slack, Options with { MessageCharacters = 2_500 });
        await DeliveredAsync(fixture, run);

        var stream = Assert.Single(slack.Streams);
        Assert.Equal(("Let me read", SlackStreamState.Stopped), (stream.Text, stream.State));
        var summary = slack.Messages[0];
        Assert.Equal((ts, "Done. The answer is below."), (summary.Ts, Markdown(summary)));
        var task = summary.Blocks![0]!["tasks"]!.AsArray().Single()!;
        Assert.Equal((tool.ToString("N"), "Let me read the retry loop."),
            (task["task_id"]!.GetValue<string>(), task["details"]!["elements"]![0]!["elements"]![0]!["text"]!.GetValue<string>()));
        var answers = slack.Messages.Skip(1).ToList();
        Assert.Equal(2, answers.Count);
        Assert.StartsWith("## One\n\n", Markdown(answers[0]), StringComparison.Ordinal);
        Assert.StartsWith("## Two\n\n", Markdown(answers[1]), StringComparison.Ordinal);
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);
        await using var check = fixture.TenantDb();
        var taken = await check.IntegrationDeliveries.SingleAsync(Ct);
        Assert.Equal(2L, (await DeliveryLeaseAsync(host, run)).Epoch);
        Assert.Equal((SlackDeliveryState.Stopped, 2), ((await check.SlackDeliveries.SingleAsync(Ct)).State, (await check.SlackDeliveries.SingleAsync(Ct)).AnswerMessages));
    }

    [Fact]
    public async Task A_long_answer_follows_in_messages_with_its_oversized_block_uploaded_once_and_its_sources_under_the_last()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, Options with { StreamSwitchCharacters = 100, MessageCharacters = 500 },
            RelayPolicy with { FailureBackoff = TimeSpan.FromMilliseconds(100) });
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Explain the retries", "1.0"));
        var line = new string('x', 600);
        var answer = "## One\n\n" + Words(300) + " See [the retry loop](cite:c1:4-9).\n\n## Two\n\n" + Words(300) + "\n\n" + line + "\n\n## Three\n\n" + Words(200) + " End [cite:c1].";
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = answer });
        await slack.WaitUntilAsync(() => slack.Messages.Count == 1);
        await CiteAsync(fixture, run, 1, "src/Retry.cs", 4, 9);
        // Setting the session active after the answer fails for a whole attempt: the next attempt posts and uploads nothing again.
        slack.Inject("agents.sessions.setStatus", SlackFault.Error("internal_error"), times: 5);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        var answers = slack.Messages.Skip(1).ToList();
        // Sections that fit start a message; the note of the block too long for one follows the section's text and the next section fits after it.
        Assert.Equal(3, answers.Count);
        Assert.StartsWith("## One\n\n", Markdown(answers[0]), StringComparison.Ordinal);
        Assert.StartsWith("## Two\n\n", Markdown(answers[1]), StringComparison.Ordinal);
        Assert.Contains("\n\n## Three\n\n", Markdown(answers[2]), StringComparison.Ordinal);
        Assert.All(answers, x => Assert.True(Markdown(x)!.Length <= 500));
        Assert.DoesNotContain(answers, x => Markdown(x)!.Contains("cite:", StringComparison.Ordinal));
        Assert.Contains(answers, x => Markdown(x)!.Contains("See the retry loop.", StringComparison.Ordinal));
        var noted = Assert.Single(answers, x => Markdown(x)!.Contains("answer-part-1.md", StringComparison.Ordinal));
        Assert.Contains($"/threads/{await ConversationAsync(fixture, run):D})", Markdown(noted), StringComparison.Ordinal);
        Assert.Equal(answers.Count + 1, slack.CallsTo("chat.postMessage").Count);
        var file = Assert.Single(slack.Files);
        Assert.Equal(("answer-part-1.md", line, true, "D0ADA", "1.0"), (file.FileName, Encoding.UTF8.GetString(file.Content!), file.Completed, file.ChannelId, file.ThreadTs));
        Assert.Equal((1, "Retry.cs:4–9"), (Citations(answers[^1].Blocks).Single().Item1, Citations(answers[^1].Blocks).Single().Item2));
        Assert.All(answers.SkipLast(1), x => Assert.Empty(Citations(x.Blocks)));
        Assert.Equal("active", slack.FindSession("D0ADA", "1.0")!.Status);

        await using var db = fixture.TenantDb();
        var upload = await db.IntegrationDeliveryUploads.SingleAsync(Ct);
        Assert.Equal((SlackRelayDelivery.UploadKey(1), file.Id), (upload.IdempotencyKey, upload.ExternalFileId));
        var delivery = await db.IntegrationDeliveries.SingleAsync(Ct);
        Assert.Equal((1, "internal_error"), (delivery.Attempts, delivery.LastErrorCode));
        Assert.Equal(answers.Count, (await db.SlackDeliveries.SingleAsync(Ct)).AnswerMessages);
    }

    [Fact]
    public async Task An_upload_without_a_response_is_repeated_and_one_file_completes()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack, Options with { StreamSwitchCharacters = 100, MessageCharacters = 500 });
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Show the log", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "Here it is:\n\n```log\n" + new string('l', 700) + "\n```" });
        await slack.WaitUntilAsync(() => slack.Messages.Count == 1);
        slack.Inject(SlackFake.UploadMethod, SlackFault.DropResponse);
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        Assert.Equal(2, slack.Files.Count);
        var completed = Assert.Single(slack.Files, x => x.Completed);
        Assert.Equal(("answer-part-1.txt", new string('l', 700)), (completed.FileName, Encoding.UTF8.GetString(completed.Content!)));
        Assert.StartsWith("Here it is:\n\n_This part is too long for a Slack message, so it's attached below as answer-part-1.txt.", Markdown(slack.Messages[1]),
            StringComparison.Ordinal);
        await using var db = fixture.TenantDb();
        Assert.Equal(completed.Id, (await db.IntegrationDeliveryUploads.SingleAsync(Ct)).ExternalFileId);
        Assert.Equal(0, (await db.IntegrationDeliveries.SingleAsync(Ct)).Attempts);
    }

    private static Task<IntegrationHosts> StartInboundAsync(IdentityFixture fixture, SlackFake slack) => StartAsync(fixture, slack);

    // The relay with the inbound processing it requires; the AI API's journal is read every 50 ms, and both processes take the invocation lifetimes.
    internal static Task<IntegrationHosts> StartRelayAsync(IdentityFixture fixture, SlackFake slack, SlackRelayOptions? options = null,
        IntegrationRelayOptions? relay = null, Corfedo.Contracts.Execution.InvocationLifetimeOptions? lifetime = null)
    {
        var values = ProfileHost.Values(new Corfedo.Ai.Journal.RunJournalOptions { Poll = TimeSpan.FromMilliseconds(50) });
        var slice = ProfileHost.Values(options ?? Options);
        foreach (var (key, value) in ProfileHost.Values(relay ?? RelayPolicy)) slice[key] = value;
        if (lifetime is not null)
            foreach (var (key, value) in ProfileHost.Values(lifetime)) values[key] = slice[key] = value;
        return StartAsync(fixture, slack, values, components: root => root.Requires<Corfedo.Channel.Integrations.Slack.Composition.SlackRelay>(),
            sliceConfiguration: slice);
    }

    internal static async Task<IntegrationInstallation> SetUpAsync(IdentityFixture fixture, IHost host, SlackFake slack, string[]? answerIn = null)
    {
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), answerIn);
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        return installation;
    }

    // Waits until the given number of runs started.
    private static async Task RunsAsync(IdentityFixture fixture, int count) =>
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return await db.AgentRuns.CountAsync(Ct) == count;
        }, $"{count} runs", TimeSpan.FromSeconds(30));

    // Processes a request and returns its run.
    internal static async Task<Guid> RequestAsync(IdentityFixture fixture, IHost host, IntegrationInstallation installation, JsonObject @event)
    {
        var message = Received(installation, @event);
        await host.ProcessAsync(message);
        await using var db = fixture.TenantDb();
        return await db.IntegrationDeliveries.Where(x => x.InboundId == message.InboundId).Select(x => x.RunId).SingleAsync(Ct);
    }

    private static async Task<Guid> ConversationAsync(IdentityFixture fixture, Guid run)
    {
        await using var db = fixture.TenantDb();
        return await db.AgentRuns.Where(x => x.Id == run).Select(x => x.ConversationId).SingleAsync(Ct);
    }

    // Records a direct message as ingress does before processing it.
    private static async Task RecordAsync(IdentityFixture fixture, IntegrationInstallation installation, RecordedInboundRequest message)
    {
        await using var db = fixture.SystemDb();
        db.IntegrationInboundRecords.Add(new()
        {
            InboundId = message.InboundId, AppId = installation.AppId, Provider = Corfedo.Data.Entities.Integrations.IntegrationProvider.Slack,
            Kind = Corfedo.Data.Entities.Integrations.IntegrationInboundKind.Event, DeduplicationKey = "Ev" + message.InboundId.ToString("N"),
            TenantId = installation.TenantId, InstallationId = installation.InstallationId, Question = Corfedo.Data.Entities.Integrations.IntegrationQuestionSource.DirectMessage,
            ReceivedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<Guid> RunOfAsync(IdentityFixture fixture, RecordedInboundRequest message)
    {
        await using var db = fixture.TenantDb();
        return await db.IntegrationDeliveries.Where(x => x.InboundId == message.InboundId).Select(x => x.RunId).SingleAsync(Ct);
    }

    // The citations of a rich text block: their index, text and link.
    private static List<(int, string, string)> Citations(JsonNode? blocks) =>
        [.. (blocks?.AsArray() ?? []).OfType<JsonObject>().Where(x => x["type"]?.GetValue<string>() == "rich_text")
            .SelectMany(x => x["elements"]!.AsArray().OfType<JsonObject>()).SelectMany(x => x["elements"]!.AsArray().OfType<JsonObject>())
            .SelectMany(x => x["type"]?.GetValue<string>() == "citation" ? [x] : x["elements"]?.AsArray().OfType<JsonObject>() ?? [])
            .Where(x => x["type"]?.GetValue<string>() == "citation")
            .Select(x => (x["index"]!.GetValue<int>(), x["text"]!.GetValue<string>(), x["url"]!.GetValue<string>()))];

    internal static string? Markdown(SlackMessage message) =>
        message.Blocks?.AsArray().OfType<JsonObject>().FirstOrDefault(x => x["type"]?.GetValue<string>() == "markdown")?["text"]?.GetValue<string>();

    private static List<(string, string)> Plan(SlackMessage message) =>
        [.. message.Blocks!.AsArray().OfType<JsonObject>().Single(x => x["type"]?.GetValue<string>() == "plan")["tasks"]!.AsArray().OfType<JsonObject>()
            .Select(x => (x["title"]!.GetValue<string>(), x["status"]!.GetValue<string>()))];
}
