using Corfedo.Ai.Execution;
using Corfedo.Ai.Journal;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Troupe.Testing;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Ai.Tests.Journal;

/// <summary>
/// Run watch readers: snapshot and contiguous replay, resets, missed signals, revocation, slow and closed readers, and replaced AI API
/// and executor processes.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WatchAgentRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The snapshot holds the streamed text of the step in progress; the events after it continue contiguously to the terminal event.
    [Fact]
    public async Task A_watch_without_a_cursor_starts_with_a_snapshot_and_follows_the_run_to_its_end()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var release = new TaskCompletionSource();
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Hold(release.Task));
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentStreamEvents.AnyAsync(x => x.Kind == AgentEventKind.TextDelta, Ct), "streamed text");

        await using var watch = ExecutionTestHost.Watch(host, new() { RunId = run }, fixture.Authority, Ct).GetAsyncEnumerator(Ct);
        var snapshot = await SnapshotAsync(watch);
        Assert.Equal((AiRunStatus.Running, null), (snapshot.Header.Status, snapshot.Header.Outcome));
        Assert.Equal(await ExecutionTestHost.RootAsync(fixture), snapshot.Header.RootAgentInstanceId);
        Assert.Equal([(1, "Partial ")], snapshot.Texts);
        Assert.Equal(0, snapshot.Header.CompletedStepNumber);
        release.SetResult();
        var events = await RestAsync(watch);

        Assert.Equal(Enumerable.Range(1, events.Count).Select(x => snapshot.Through + x), events.Select(x => x.Sequence));
        Assert.Equal("run_completed", events[^1].Kind);
        Assert.Equal("answer.", string.Concat(events.Where(x => x.Kind == "text_delta")
            .Select(x => ((TextDeltaEvent)AgentEventPayloads.Deserialize(x.Payload)).Text)));
        // The payload is the stored JSON text with its discriminator first.
        Assert.StartsWith("{\"kind\":\"run_completed\",\"outcome\":\"completed\"", events[^1].Payload);
        await using var db = fixture.TenantDb();
        Assert.Equal(events[^1].Sequence, (await db.AgentRuns.SingleAsync(Ct)).LastEventSequence);
    }

    // The root's lost attempt streamed text that its new attempt supersedes: the snapshot holds the new attempt's text only.
    [Fact]
    public async Task A_snapshot_holds_only_the_streamed_text_of_the_root_s_current_attempt()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Hold().Hold());
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentStreamEvents.AnyAsync(x => x.Kind == AgentEventKind.TextDelta, Ct), "streamed text");
        await ExecutionTestHost.ExpireLeaseAsync(host, await ExecutionTestHost.RootAsync(fixture));
        await ExecutionTestHost.UntilAsync(fixture, async db => await db.AgentStreamEvents.CountAsync(x => x.Kind == AgentEventKind.TextDelta, Ct) == 2,
            "the second attempt's text");

        await using var watch = ExecutionTestHost.Watch(host, new() { RunId = run }, fixture.Authority, Ct).GetAsyncEnumerator(Ct);
        var snapshot = await SnapshotAsync(watch);
        Assert.Equal([(1, "Partial ")], snapshot.Texts);
        Assert.Equal(0, snapshot.Header.CompletedStepNumber);
    }

    // A committed step's text comes from the transcript and its deltas are not repeated; the next step's streamed text follows.
    [Fact]
    public async Task A_snapshot_holds_committed_steps_once_and_then_the_step_in_progress()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Call((ExecutionTestHost.OpenEditor.Name, new() { ["path"] = "src/a.cs" })).Hold();
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor])).RunId!.Value;
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentWaits.AnyAsync(x => x.State == AgentWaitState.Open, Ct), "open client wait");
        Guid call;
        int deltas;
        await using (var db = fixture.TenantDb())
            (call, deltas) = (await db.AgentWaits.Select(x => x.ToolInvocationId).SingleAsync(Ct),
                await db.AgentStreamEvents.CountAsync(x => x.Kind == AgentEventKind.TextDelta, Ct));
        await ExecutionTestHost.Invoke(host, new SubmitClientToolResultsRequest { RunId = run, Results = [new() { ToolInvocationId = call, Result = "{}" }] }, fixture.Authority);
        await ExecutionTestHost.UntilAsync(fixture, async db => await db.AgentStreamEvents.CountAsync(x => x.Kind == AgentEventKind.TextDelta, Ct) > deltas,
            "the next step's text");

        await using var watch = ExecutionTestHost.Watch(host, new() { RunId = run }, fixture.Authority, Ct).GetAsyncEnumerator(Ct);
        var snapshot = await SnapshotAsync(watch);
        Assert.Equal([(1, "Looking."), (2, "Partial ")], snapshot.Texts);
        Assert.Equal(1, snapshot.Header.CompletedStepNumber);
    }

    // Pages of one event each, by the byte budget, still replay contiguously.
    [Fact]
    public async Task A_cursor_replays_the_later_events_and_a_cursor_at_the_end_of_an_ended_run_reads_nothing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Answer("Done."), journal: ExecutionTestHost.FastJournal with { PageBytes = 1 });
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        var run = started.RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        var last = await LastSequenceAsync(fixture);

        var frames = await AllAsync(ExecutionTestHost.Watch(host, new() { RunId = run, AfterSequence = started.AfterSequence }, fixture.Authority, Ct));
        Assert.All(frames, x => Assert.Equal(WatchAgentRunItemKind.Event, x.Kind));
        var root = await ExecutionTestHost.RootAsync(fixture);
        Assert.All(frames, x => Assert.Equal(root, x.RootAgentInstanceId));
        Assert.Equal(Enumerable.Range((int)started.AfterSequence + 1, (int)(last - started.AfterSequence)).Select(x => (long)x),
            frames.Select(x => x.Event!.Sequence));
        Assert.Empty(await AllAsync(ExecutionTestHost.Watch(host, new() { RunId = run, AfterSequence = last }, fixture.Authority, Ct)));
    }

    // A signal that never arrives leaves the reader to follow the run through its poll: every process drops its journal signals. The heartbeat
    // is the production default, so the reader that its poll does not wake waits for it, and the run's events arriving before any heartbeat
    // show that the poll moved the reader.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reader_without_signals_follows_the_run_by_polling(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var release = new TaskCompletionSource();
        var model = new ScriptedModel().Hold(release.Task);
        var dropped = new UnheardRunEvents.Count();
        var journal = ExecutionTestHost.FastJournal with { Poll = TimeSpan.FromMilliseconds(200), Heartbeat = new RunJournalOptions().Heartbeat };
        await using var hosts = await RunHosts.StartAsync(fixture, split, model, journal: journal, overrides: builder => builder.ReplaceForTest<IWorkSignals>(
            "unheard-run-events", ServiceDescriptor.Singleton<IWorkSignals>(provider => new UnheardRunEvents(
                new WorkSignals(provider.GetRequiredService<ISignalTransport>(), provider.GetRequiredService<ILoggerFactory>()), dropped))));
        var run = (await hosts.StartRunAsync(seeded.Profile)).RunId!.Value;
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await using var watch = hosts.Watch(new() { RunId = run }, Ct).GetAsyncEnumerator(Ct);
        var snapshot = await SnapshotAsync(watch);
        release.SetResult();
        var frames = await RestFramesAsync(watch).WaitAsync(journal.Heartbeat, Ct);
        Assert.All(frames, frame => Assert.Equal(WatchAgentRunItemKind.Event, frame.Kind));
        Assert.Equal(snapshot.Through + 1, frames[0].Event!.Sequence);
        Assert.Equal("run_completed", frames[^1].Event!.Kind);
        Assert.True(dropped.Value > 0);
    }

    // The process's Work signals hub, as Work registers it, without the journal's: sends on the run event topic are dropped and counted.
    private sealed class UnheardRunEvents(IWorkSignals signals, UnheardRunEvents.Count dropped) : IWorkSignals
    {
        public sealed class Count { public int Value; }

        public ValueTask SendAsync(WorkTransaction transaction, SignalTopic topic, string key, CancellationToken cancellationToken) =>
            Drop(topic) ? ValueTask.CompletedTask : signals.SendAsync(transaction, topic, key, cancellationToken);

        public ValueTask SendAsync(SignalTopic topic, string key, CancellationToken cancellationToken) =>
            Drop(topic) ? ValueTask.CompletedTask : signals.SendAsync(topic, key, cancellationToken);

        public IDisposable Subscribe(SignalTopic topic, ISignalSubscriber subscriber) => signals.Subscribe(topic, subscriber);

        private bool Drop(SignalTopic topic)
        {
            if (topic != RunEventSignals.Topic) return false;
            Interlocked.Increment(ref dropped.Value);
            return true;
        }
    }

    // Purging an ended run's text raises its replay floor: an earlier cursor is reset with a snapshot of the committed answer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expired_text_resets_an_earlier_cursor_with_the_committed_answer(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        await using var hosts = await RunHosts.StartAsync(fixture, split, new ScriptedModel().Answer("Done."));
        var run = (await hosts.StartRunAsync(seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        var last = await LastSequenceAsync(fixture);
        Assert.False(await hosts.System(new PurgeRunText { TenantId = fixture.Tenant, RunId = run }));
        await using (var db = fixture.TenantDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ai.runs SET \"CompletedAt\" = \"CompletedAt\" - interval '8 days' WHERE \"Id\" = {run}", Ct);
        Assert.Contains(await hosts.System(new ScanRunTextRetention()), x => x.RunId == run);
        Assert.True(await hosts.System(new PurgeRunText { TenantId = fixture.Tenant, RunId = run }));
        Assert.False(await hosts.System(new PurgeRunText { TenantId = fixture.Tenant, RunId = run }));
        await using (var db = fixture.TenantDb())
        {
            Assert.False(await db.AgentStreamEvents.AnyAsync(x => x.Kind == AgentEventKind.TextDelta, Ct));
            Assert.Equal(last, (await db.AgentRuns.SingleAsync(Ct)).ReplayFloor);
        }

        var frames = await AllAsync(hosts.Watch(new() { RunId = run, AfterSequence = 1 }, Ct));
        Assert.Equal((WatchAgentRunItemKind.Reset, AgentRunResetReason.BelowReplayFloor, last), (frames[0].Kind, frames[0].ResetReason, frames[0].ThroughSequence));
        Assert.Equal((AiRunStatus.Terminal, AiRunOutcome.Completed, 1), (frames[1].Snapshot!.Status, frames[1].Snapshot!.Outcome, frames[1].Snapshot!.CompletedStepNumber));
        Assert.Equal((1, "Done."), (frames[2].Text!.StepNumber, frames[2].Text!.Text));
        Assert.Equal((WatchAgentRunItemKind.SnapshotEnd, last), (frames[3].Kind, frames[3].ThroughSequence));
        Assert.Equal(4, frames.Count);
        Assert.Empty(await AllAsync(hosts.Watch(new() { RunId = run, AfterSequence = last }, Ct)));
    }

    // A cursor ahead of the journal or beyond the replay window is reset; one within it replays.
    [Fact]
    public async Task Ahead_and_far_behind_cursors_are_reset()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Answer("Done."),
            journal: ExecutionTestHost.FastJournal with { PageSize = 1, MaximumBehind = 1 });
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        var last = await LastSequenceAsync(fixture);

        foreach (var (after, reason) in new[] { (last + 5, AgentRunResetReason.AheadOfJournal), (1L, AgentRunResetReason.TooFarBehind) })
        {
            var frames = await AllAsync(ExecutionTestHost.Watch(host, new() { RunId = run, AfterSequence = after }, fixture.Authority, Ct));
            Assert.Equal((WatchAgentRunItemKind.Reset, reason), (frames[0].Kind, frames[0].ResetReason));
            Assert.Equal(WatchAgentRunItemKind.SnapshotEnd, frames[^1].Kind);
        }
        var replayed = Assert.Single(await AllAsync(ExecutionTestHost.Watch(host, new() { RunId = run, AfterSequence = last - 1 }, fixture.Authority, Ct)));
        Assert.Equal(("run_completed", last), (replayed.Event!.Kind, replayed.Event.Sequence));
    }

    [Fact]
    public async Task Another_actor_s_run_is_not_disclosed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        var member = fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() };
        foreach (var target in new[] { run, Guid.NewGuid() })
        {
            var failure = await Assert.ThrowsAsync<OperationFailure>(() => AllAsync(ExecutionTestHost.Watch(host, new() { RunId = target }, member, Ct)));
            Assert.Equal((FailureCode.NotFound, "The run does not exist."), (failure.Code, failure.Message));
        }
    }

    // Revoked membership fails the next page; the run is not affected by its reader.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revocation_during_a_stream_fails_the_reader_and_leaves_the_run_running(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var release = new TaskCompletionSource();
        var model = new ScriptedModel().Hold(release.Task);
        await using var hosts = await RunHosts.StartAsync(fixture, split, model);
        var run = (await hosts.StartRunAsync(seeded.Profile)).RunId!.Value;
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await using var watch = hosts.Watch(new() { RunId = run }, Ct).GetAsyncEnumerator(Ct);
        await SnapshotAsync(watch);
        await using (var db = fixture.TenantDb())
            await db.Memberships.Where(x => x.ActorId == fixture.Actor).ExecuteUpdateAsync(setters =>
                setters.SetProperty(x => x.State, Corfedo.Data.Entities.Identity.MembershipState.Suspended), Ct);
        var failure = await Record.ExceptionAsync(async () =>
        {
            while (await watch.MoveNextAsync()) { }
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.IsType<OperationFailure>(failure);

        release.SetResult();
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        await using var ended = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await ended.AgentRuns.SingleAsync(Ct)).Outcome);
    }

    // A reader that stops pulling holds no page and never blocks the run; when it resumes beyond the window it is reset. Closing a stream
    // never cancels its run, and an idle stream sends heartbeats with the last committed sequence.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Slow_and_closed_readers_never_hold_back_the_run(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var tool = ExecutionTestHost.OpenEditor.Name;
        var model = new ScriptedModel().Call((tool, new() { ["path"] = "src/a.cs" })).Answer(new string('x', 4_000));
        await using var hosts = await RunHosts.StartAsync(fixture, split, model,
            journal: ExecutionTestHost.FastJournal with { PageSize = 1, MaximumBehind = 1 });
        var run = (await hosts.StartRunAsync(seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor])).RunId!.Value;
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentWaits.AnyAsync(x => x.State == AgentWaitState.Open, Ct), "open client wait");

        await using (var closed = hosts.Watch(new() { RunId = run }, Ct).GetAsyncEnumerator(Ct))
        {
            var snapshot = await SnapshotAsync(closed);
            Assert.Equal(AiRunStatus.WaitingForClient, snapshot.Header.Status);
            var wait = Assert.Single(snapshot.Header.OpenWaits);
            Assert.Equal((AiWaitKind.ClientTool, tool, """{"path":"src/a.cs"}"""), (wait.Kind, wait.Name, wait.Arguments));
            Assert.True(await closed.MoveNextAsync());
            Assert.Equal((WatchAgentRunItemKind.Heartbeat, snapshot.Through), (closed.Current.Kind, closed.Current.LastCommittedSequence));
        }
        await using (var db = fixture.TenantDb())
            Assert.Null((await db.AgentRuns.SingleAsync(Ct)).CancellationRequestedAt);

        await using var slow = hosts.Watch(new() { RunId = run }, Ct).GetAsyncEnumerator(Ct);
        var held = await SnapshotAsync(slow);
        Guid call;
        await using (var db = fixture.TenantDb()) call = await db.AgentWaits.Select(x => x.ToolInvocationId).SingleAsync(Ct);
        Assert.Equal(SubmitClientToolResultOutcome.Accepted, (await hosts.Invoke(
            new SubmitClientToolResultsRequest { RunId = run, Results = [new() { ToolInvocationId = call, Result = """{"opened":true}""" }] })).Outcomes.Single().Outcome);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        Assert.True(await LastSequenceAsync(fixture) - held.Through > 1);

        // Over gRPC the AI API reader runs ahead of its slow consumer within the transport's flow-control window, so it can be reset more
        // than once; its last reset holds the ended run.
        var frames = await RestFramesAsync(slow);
        Assert.Equal((WatchAgentRunItemKind.Reset, AgentRunResetReason.TooFarBehind), (frames[0].Kind, frames[0].ResetReason));
        var last = frames.FindLastIndex(x => x.Kind == WatchAgentRunItemKind.Reset);
        Assert.Equal(AiRunOutcome.Completed, frames[last + 1].Snapshot!.Outcome);
        Assert.Equal(new string('x', 4_000), string.Concat(frames.Skip(last).Where(x => x.Text?.StepNumber == 2).Select(x => x.Text!.Text)));
    }

    // The reader's AI API and the run's executor are replaced while the run streams: combined, another process takes over both roles; split,
    // AI API restarts and the executor restarts independently. The reader resumes from its cursor on the new AI API by contiguous replay to
    // the terminal event, with no executor affinity.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reader_resumes_from_its_cursor_on_another_ai_api_after_restarts(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        // The first executor holds its call until it is stopped and must keep its lease until then. A 3 s lease can expire under suite load,
        // and the executor then reclaims the run itself; the production lease and transaction timeout hold, and the stop releases at once.
        var options = ExecutionTestHost.Fast with { Lease = new AgentExecutionOptions().Lease, TransactionTimeout = new AgentExecutionOptions().TransactionTimeout };
        var first = new ScriptedModel().Hold();
        await using var hosts = await RunHosts.StartAsync(fixture, split, first, options);
        var run = (await hosts.StartRunAsync(seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentStreamEvents.AnyAsync(x => x.Kind == AgentEventKind.TextDelta, Ct), "streamed text");

        long cursor;
        using (var reader = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            await using var watch = hosts.Watch(new() { RunId = run }, reader.Token).GetAsyncEnumerator(reader.Token);
            var snapshot = await SnapshotAsync(watch);
            Assert.Equal(AiRunStatus.Running, snapshot.Header.Status);
            Assert.Equal([(1, "Partial ")], snapshot.Texts);
            cursor = snapshot.Through;
            await reader.CancelAsync();
        }
        var executor = hosts.Executor;
        if (split)
        {
            await hosts.RestartApiAsync();
            await hosts.StopAsync(executor);
            await hosts.StartExecutorAsync(new ScriptedModel().Answer("Recovered answer."), options);
        }
        else
        {
            await hosts.StartExecutorAsync(new ScriptedModel().Answer("Recovered answer."), options);
            await hosts.StopAsync(executor);
        }

        List<AgentRunEvent> events = [];
        await using (var resumed = hosts.Watch(new() { RunId = run, AfterSequence = cursor }, Ct).GetAsyncEnumerator(Ct))
            while (await resumed.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct))
            {
                Assert.NotEqual(WatchAgentRunItemKind.Reset, resumed.Current.Kind);
                if (resumed.Current.Event is { } item) events.Add(item);
            }
        Assert.Equal(Enumerable.Range(1, events.Count).Select(x => cursor + x), events.Select(x => x.Sequence));
        Assert.Equal("run_completed", events[^1].Kind);
        Assert.Contains(events, x => x.Kind == "attempt_started");
        Assert.Equal("Recovered answer.", string.Concat(events.Where(x => x.Kind == "text_delta")
            .Select(x => ((TextDeltaEvent)AgentEventPayloads.Deserialize(x.Payload)).Text)));
        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
    }

    // A subagent waiting on a client tool is cancelled when its parent's wait times out: its call is journaled as completed with
    // cancelled, so a reader applying the live events holds the same open tools, waits and status as a fresh snapshot.
    [Fact]
    public async Task A_cancelled_subtree_s_client_wait_ends_in_the_live_view_as_in_a_fresh_snapshot()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Open the reader.";
        var release = new TaskCompletionSource();
        var child = new ScriptedModel().Call((ExecutionTestHost.OpenEditor.Name, new() { ["path"] = "src/a.cs" }));
        var model = new ScriptedModel().Call((Corfedo.Ai.Prompts.CoreTools.Delegate, new() { ["task"] = task })).Hold(release.Task).Route(task, child);
        using var host = await ExecutionTestHost.StartAsync(fixture, model, options: ExecutionTestHost.Fast with { SubagentWait = TimeSpan.FromSeconds(10) });
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor])).RunId!.Value;
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentWaits.AnyAsync(x => x is ClientToolWait && x.State == AgentWaitState.Open, Ct),
            "open client wait");

        await using var watch = ExecutionTestHost.Watch(host, new() { RunId = run }, fixture.Authority, Ct).GetAsyncEnumerator(Ct);
        var snapshot = await SnapshotAsync(watch);
        Assert.Equal(AiRunStatus.WaitingForClient, snapshot.Header.Status);
        var tools = snapshot.Header.Tools.Where(x => x.State == AiRunToolState.Started).Select(x => x.ToolInvocationId).ToHashSet();
        var waits = snapshot.Header.OpenWaits.Select(x => x.ToolInvocationId).ToHashSet();
        Assert.Equal(2, waits.Count);
        var status = snapshot.Header.Status;
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        // The root's held call streams once the subagent timed out; the events up to it are the cancellation's.
        var through = await LastSequenceAsync(fixture);
        List<AgentEventPayload> events = [];
        while (events.Count < through - snapshot.Through && await watch.MoveNextAsync())
            if (watch.Current.Event is { } item) events.Add(AgentEventPayloads.Deserialize(item.Payload));
        foreach (var payload in events)
            switch (payload)
            {
                case ToolStartedEvent started: tools.Add(started.ToolInvocationId); break;
                case WaitStartedEvent started: waits.Add(started.ToolInvocationId); break;
                case ToolCompletedEvent completed: tools.Remove(completed.ToolInvocationId); waits.Remove(completed.ToolInvocationId); break;
                case RunStateChangedEvent changed: status = (AiRunStatus)changed.Status; break;
            }

        await using (var db = fixture.TenantDb())
        {
            var call = await db.ToolInvocations.SingleAsync(x => x.Name == ExecutionTestHost.OpenEditor.Name, Ct);
            Assert.Equal((ToolInvocationState.Failed, "cancelled"), (call.State, call.ErrorCode));
            Assert.Contains(events.OfType<ToolCompletedEvent>(), x => x.ToolInvocationId == call.ToolInvocationId && x.ErrorCode == "cancelled");
        }
        await using var fresh = ExecutionTestHost.Watch(host, new() { RunId = run }, fixture.Authority, Ct).GetAsyncEnumerator(Ct);
        var current = (await SnapshotAsync(fresh)).Header;
        Assert.Equal(current.Status, status);
        Assert.Equal(current.Tools.Where(x => x.State == AiRunToolState.Started).Select(x => x.ToolInvocationId).Order(), tools.Order());
        Assert.Equal(current.OpenWaits.Select(x => x.ToolInvocationId).Order(), waits.Order());
        Assert.Equal(AiRunStatus.Running, status);
        Assert.Empty(waits);
        release.SetResult();
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
    }

    private sealed record Snapshot(AgentRunSnapshot Header, IReadOnlyList<(int Step, string Text)> Texts, long Through);

    private static async Task<Snapshot> SnapshotAsync(IAsyncEnumerator<WatchAgentRunItem> watch)
    {
        Assert.True(await watch.MoveNextAsync());
        var header = Assert.IsType<AgentRunSnapshot>(watch.Current.Snapshot);
        List<(int, string)> texts = [];
        while (await watch.MoveNextAsync() && watch.Current.Kind == WatchAgentRunItemKind.SnapshotText) texts.Add((watch.Current.Text!.StepNumber, watch.Current.Text.Text));
        Assert.Equal((WatchAgentRunItemKind.SnapshotEnd, header.ThroughSequence), (watch.Current.Kind, watch.Current.ThroughSequence));
        return new(header, texts, header.ThroughSequence);
    }

    // The events until the stream ends, heartbeats left out.
    private static async Task<List<AgentRunEvent>> RestAsync(IAsyncEnumerator<WatchAgentRunItem> watch) =>
        [.. (await RestFramesAsync(watch)).Where(x => x.Kind != WatchAgentRunItemKind.Heartbeat).Select(x => x.Event!)];

    private static async Task<List<WatchAgentRunItem>> RestFramesAsync(IAsyncEnumerator<WatchAgentRunItem> watch)
    {
        List<WatchAgentRunItem> frames = [];
        while (await watch.MoveNextAsync()) frames.Add(watch.Current);
        return frames;
    }

    private static async Task<List<WatchAgentRunItem>> AllAsync(IAsyncEnumerable<WatchAgentRunItem> watch)
    {
        await using var frames = watch.GetAsyncEnumerator(Ct);
        return await RestFramesAsync(frames);
    }

    private static async Task<long> LastSequenceAsync(Corfedo.Testing.Identity.IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        return (await db.AgentRuns.SingleAsync(Ct)).LastEventSequence;
    }
}
