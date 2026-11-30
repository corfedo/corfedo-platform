using Corfedo.Runtime.Execution;
using System.Text;
using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Channel.Integrations.Slack.Inbound;
using Corfedo.Channel.Integrations.Deliveries.Answer;
using Corfedo.Channel.Integrations.Deliveries.Relay;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Snapshots;
using Corfedo.Work;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Slack.Relay;

/// <summary>
/// Carries one run's answer to its Slack thread while this process holds the delivery's lease (<see cref="DeliveryHandler"/>). Every
/// database change is a system operation that guards the lease, so a holder that lost it changes nothing. It reads the run with a watch as its requester
/// through the installation, from a snapshot, and reads the installation's credential before every call, so a replaced token applies to the
/// next call; an installation that is no longer eligible (<see cref="IntegrationCredential"/>), including a watch whose revalidation fails,
/// ends the delivery without Slack calls.
/// <list type="number">
/// <item>The first call sets the session <c>processing</c> with the question as its title and the requester as initiator, which Slack
/// keeps only from the status that created the session: a thread is named by its first answered question, and never renamed.</item>
/// <item>Root text (steps separated by a blank line) and tool calls as task updates in the stream's plan stream at most once per append
/// interval, doubled on a rate limit and after its <c>Retry-After</c>. Text follows Slack's link rules (<see cref="AnswerMarkdown"/>) and
/// streams as far as they settle, so a citation streams as its label. In channels the stream names the requester whose access answers.</item>
/// <item>A stream near its time or character limit, one Slack refused, rate limited aside, or that may have applied an append it did not
/// confirm, and text already streamed that the run replaced, switch once to a progress message: open tasks close with a note, the stream
/// stops with the session still <c>processing</c>, and a plan of the run's tool calls is updated with <c>chat.update</c>.</item>
/// <item>At the end the relay reads the run's stored answer, its steps and evidence from its conversation, as Web does. The stream stops with
/// the rest of the text and the cited sources below it (<see cref="AnswerSources"/>). When the stored answer is not the text streamed,
/// which then holds the text of earlier steps, the stopped stream is replaced (<c>chat.update</c>; an open stream cannot be) by the plan,
/// each earlier step's text under the task it led to, and the answer with its sources. A progress message shows the final states and the
/// answer follows in messages split within Slack's limit (<see cref="AnswerSplit"/>), the last with the sources; a block too
/// long for a message is uploaded as a file after the message holding its note, once per idempotency key. A run without an answer gets its
/// outcome. The session becomes <c>active</c>, the delivery ends with what its reader was shown (how the run ended and whether answer text
/// was delivered), and its session moves on.</item>
/// </list>
/// What a takeover depends on commits before the next Slack call, each answer message and upload included. A takeover never appends to a stream it did not start: it stops a known
/// stream with a note and starts again, or continues a progress message.
/// <para>
/// A failed attempt that may succeed when repeated, such as Slack still unavailable after the call's retries, is recorded and the delivery
/// waits for its next attempt (<see cref="IntegrationRelayOptions.BackoffAfter"/>) in the transaction that ends its lease. After the maximum failures, or at once for a failure that
/// cannot succeed when repeated (Slack refused a call, the run can no longer be read, the installation no longer admits work or its bot token
/// was rejected, which requires reauthorization), the delivery fails: a known stream stops, the thread is told that the
/// answer could not be delivered and the session becomes <c>active</c>, as far as Slack accepts it; a run still in progress is cancelled, since
/// its answer reaches no one, and the delivery ends as failed. Its thread moves on to the next request once the run has ended.
/// </para>
/// <para>
/// A delivery whose conversation was deleted (<see cref="IntegrationDelivery.WithdrawnAt"/>, seen at its claim, by a cancellation request of its
/// lease or at the commit before a Slack call, or a conversation read that fails with <see cref="FailureCode.ConversationDeleted"/> before the withdrawal arrives)
/// posts nothing more of the answer: an answer in progress closes with <see cref="DeletedNote"/>, the session becomes <c>active</c>, and the
/// delivery ends as withdrawn, so its thread moves on at once. A failure checks for the deletion before it is recorded or announced. An answer
/// already shown in full ends as delivered.
/// </para>
/// </summary>
public sealed class SlackRelayDelivery(Lease<Guid> lease, DeliveryRecord record, IntegrationRelayOptions relay, SlackRelayOptions options, SlackWebApi slack,
    IIntegrationAgentRuns runs, OperationInvoker destination, SnapshotStore<Guid, IntegrationCredential> credentials, HostingOptions hosting, TimeProvider time,
    ILogger logger) : IProviderDelivery
{
    public const string ContinuesBelow = "The answer continues below.", Interrupted = "Interrupted. The answer continues below.";
    public const string ProgressText = "Still working on this. The answer will appear below when it's ready.", PlanTitle = "Progress";
    public const string Undelivered = "Sorry, I couldn't deliver this answer. Try asking again.";
    public const string DeletedNote = "_Stopped because this conversation was deleted in Corfedo. Your next message starts a new conversation._";
    private const int Attempts = 5;
    private const int PlanTasks = 50;

    private RelayRunWatch _watch = null!;
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly Dictionary<string, SlackTaskState> _sentTasks = [];
    private readonly IntegrationDelivery _delivery = record.Delivery;
    private SlackDelivery _slack = null!;
    private volatile bool _withdrawn;
    private bool _planTitled;
    private string _streamed = "";
    private readonly Uri _origin = hosting.WorkspaceOrigin(record.WorkspaceSlug);
    private volatile int _characters;
    private DateTimeOffset _nextUpdate;
    private readonly Guid _runId = lease.Key;

    private bool InChannel => !_delivery.ExternalChannelId.StartsWith('D');

    /// <summary>Tells the delivery that its conversation was deleted; it closes at its next step.</summary>
    public void Withdraw()
    {
        _withdrawn = true;
        Changed();
    }

    /// <summary>
    /// Delivers the answer until the delivery ends, records a failed attempt that gives the delivery back, or the lease is lost
    /// (<see cref="DeliveryLeaseLost"/>). The cursor and the stream's characters are committed every progress interval meanwhile.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _slack = await destination.InvokeSystemAsync(new ReadSlackDelivery { TenantId = _delivery.TenantId, RunId = _runId }, cancellationToken);
        _characters = _slack.StreamedCharacters;
        _watch = new RelayRunWatch(runs, Actor(), _runId, _delivery.Cursor, relay.Poll, time, logger, Changed);

        using var recording = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var progress = RecordProgressAsync(recording.Token);
        try { await DeliverOrEndAsync(cancellationToken); }
        finally
        {
            await recording.CancelAsync();
            await progress;
        }
    }

    private async Task DeliverOrEndAsync(CancellationToken cancellationToken)
    {
        var admitted = await credentials.EligibleAsync(_delivery.TenantId, _delivery.InstallationId, cancellationToken) is not null;
        string? failed = null;
        var (notify, answered, withdrawn) = (true, false, _delivery.WithdrawnAt is not null);
        try
        {
            if (!withdrawn)
            {
                if (!admitted) throw new RelayInstallationInactive();
                answered = await DeliverAsync(cancellationToken);
            }
        }
        catch (RelayConversationDeleted)
        {
            withdrawn = true;
        }
        catch (RelayInstallationInactive)
        {
            logger.LogInformation("The installation of run {RunId}'s delivery is no longer eligible; the delivery fails.", _runId);
            (failed, notify) = (IntegrationErrorCodes.InstallationInactive, false);
        }
        catch (SlackCallFailure failure) when (failure.TokenRejected)
        {
            logger.LogWarning("Slack rejected the bot token of installation {InstallationId}; the delivery of run {RunId} fails.",
                _delivery.InstallationId, _runId);
            await destination.InvokeSystemAsync(new RequireSlackReauthorization { TenantId = _delivery.TenantId, InstallationId = _delivery.InstallationId }, cancellationToken);
            (failed, notify) = (Code(failure.ErrorCode), false);
        }
        catch (SlackCallFailure failure) when (!failure.Transient)
        {
            logger.LogWarning(failure, "Slack refused the delivery of run {RunId} ({ErrorCode}); the delivery fails.", _runId, failure.ErrorCode);
            failed = Code(failure.ErrorCode);
        }
        catch (RelayRunUnreadable)
        {
            failed = IntegrationErrorCodes.RunUnreadable;
        }
        catch (Exception error) when (error is not DeliveryLeaseLost && !cancellationToken.IsCancellationRequested)
        {
            var code = error is SlackCallFailure slackFailure ? Code(slackFailure.ErrorCode) : IntegrationErrorCodes.Unexpected;
            var attempt = _delivery.Attempts + 1;
            if (attempt >= relay.MaximumFailures)
            {
                logger.LogWarning(error, "The delivery of run {RunId} failed ({ErrorCode}) for the last of {Attempts} attempts; the delivery fails.",
                    _runId, code, attempt);
                failed = code;
            }
            else
            {
                var backoff = relay.BackoffAfter(attempt);
                // A delivery whose conversation was deleted is withdrawn instead of waiting for its next attempt.
                var hold = await destination.InvokeSystemAsync(new RecordDeliveryFailure
                    { TenantId = _delivery.TenantId, Lease = lease, ErrorCode = code, Backoff = backoff }, cancellationToken);
                if (hold == DeliveryHold.Lost)
                    throw new DeliveryLeaseLost($"The delivery of run {_runId} was taken over before its failure was recorded.");
                if (hold == DeliveryHold.Held)
                {
                    logger.LogWarning(error, "The delivery of run {RunId} failed ({ErrorCode}, attempt {Attempt}); it is retried in {Backoff}.",
                        _runId, code, attempt, backoff);
                    return;
                }
                withdrawn = true;
            }
        }

        // A failure after the conversation was deleted, such as its run no longer readable, is the deletion.
        if (failed is not null && await HoldAsync(cancellationToken) == DeliveryHold.Withdrawn) (failed, withdrawn) = (null, true);

        // The delivery ends as withdrawn, as failed, or with how its run ended.
        var session = Session();
        if (withdrawn)
        {
            logger.LogInformation("The conversation of run {RunId} was deleted; its delivery is withdrawn.", _runId);
            await CloseWithdrawnAsync(cancellationToken);
            if (!await destination.InvokeSystemAsync(new EndWithdrawnDelivery { Session = session, InboundId = _delivery.InboundId, Lease = lease }, cancellationToken))
                throw new DeliveryLeaseLost($"The delivery of run {_runId} was taken over before it was withdrawn.");
            return;
        }

        if (failed is not null)
        {
            if (notify) await NotifyUndeliveredAsync(cancellationToken);
            await CancelRunAsync(cancellationToken);
        }

        IntegrationRunEnding? ending = null;
        string? runFailure = null;
        if (failed is null)
            lock (_watch.Run)
            {
                ending = RelayOutcome.Ending(_watch.Run.Outcome);
                if (ending == IntegrationRunEnding.Failed) runFailure = _watch.Run.FailureCategory;
            }
        if (!await destination.InvokeSystemAsync(new EndDelivery
            {
                Session = session, InboundId = _delivery.InboundId, Lease = lease, ErrorCode = failed, Ending = ending, Answered = failed is null && answered,
                RunFailure = runFailure
            }, cancellationToken))
            throw new DeliveryLeaseLost($"The delivery of run {_runId} was taken over before it ended.");
    }

    // Whether answer text was delivered.
    private async Task<bool> DeliverAsync(CancellationToken cancellationToken)
    {
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watch = _watch.FollowAsync(watching.Token);
        try
        {
            await TakeOverAsync(cancellationToken);
            await BeginSessionAsync(cancellationToken);
            return await RelayAsync(cancellationToken);
        }
        finally
        {
            await watching.CancelAsync();
            try { await watch; }
            catch (OperationCanceledException) { }
        }
    }

    private void Changed()
    {
        if (_changed.CurrentCount == 0)
            try { _changed.Release(); }
            catch (SemaphoreFullException) { }
    }

    // A stream this relay did not start is never appended to: a known one stops with a note, and the answer starts again from the snapshot.
    private async Task TakeOverAsync(CancellationToken cancellationToken)
    {
        if (_slack.State is not (SlackDeliveryState.Starting or SlackDeliveryState.Streaming)) return;
        if (_slack is { State: SlackDeliveryState.Streaming, StreamTimestamp: { } ts })
            await BestEffortAsync(token => slack.StopStreamAsync(token, _delivery.ExternalChannelId, ts, new() { Markdown = "\n\n" + Interrupted },
                SlackSessionStatus.Processing, cancellationToken), "stop an interrupted stream", cancellationToken);
        _characters = 0;
        await CommitAsync(x => (x.State, x.StreamTimestamp, x.StreamStartedAt) = (SlackDeliveryState.Pending, null, null), cancellationToken);
    }

    // Slack sets a session's title and initiator only with the status that creates it, so a thread is named by its first answered question.
    private async Task BeginSessionAsync(CancellationToken cancellationToken)
    {
        if (_slack.SessionStatus != SlackSessionState.None) return;
        await SendAsync(token => slack.SetSessionStatusAsync(token, _delivery.ExternalChannelId, _delivery.ExternalThreadId, SlackSessionStatus.Processing,
            _slack.Title, _slack.RecipientUserId, cancellationToken), cancellationToken);
        await CommitAsync(x => (x.SessionStatus, x.SessionStatusAt, x.Title) = (SlackSessionState.Processing, time.GetUtcNow(), null), cancellationToken);
    }

    private async Task<bool> RelayAsync(CancellationToken cancellationToken)
    {
        var interval = options.Append;
        var nextAppend = time.GetUtcNow();
        var updatedTools = -1;
        while (true)
        {
            await _changed.WaitAsync(options.Append, cancellationToken);
            string text;
            IReadOnlyList<SlackTask> tools;
            int toolsVersion;
            bool ready, ended, replaced, unreadable, inactive;
            AiRunStatus status;
            lock (_watch.Run)
            {
                (ready, ended, replaced, unreadable, inactive, status, toolsVersion) =
                    (_watch.Run.Ready, _watch.Run.Ended, _watch.Run.Replaced, _watch.Unreadable, _watch.Inactive, _watch.Run.Status, _watch.Run.ToolsVersion);
                text = _slack.State == SlackDeliveryState.Progress ? "" : Settled(_watch.Run.Text(), _watch.Run.Ended);
                tools = Tasks(_watch.Run.Tools());
            }

            if (_withdrawn) throw new RelayConversationDeleted();
            if (inactive) throw new RelayInstallationInactive();
            if (unreadable) throw new RelayRunUnreadable();
            if (!ready) continue;

            var now = time.GetUtcNow();
            if (!ended) await StatusAsync(status == AiRunStatus.WaitingForClient ? SlackSessionState.Suspended : SlackSessionState.Processing, cancellationToken);
            if (_slack.State == SlackDeliveryState.Stopped)
            {
                if (!ended) continue;
                return await FinishStoppedAsync(await FinalAsync(cancellationToken), cancellationToken);
            }

            if (_slack.State != SlackDeliveryState.Progress)
            {
                // Text already streamed that no longer starts the answer cannot be taken back.
                var pending = text.StartsWith(_streamed, StringComparison.Ordinal) ? text[_streamed.Length..] : null;
                var streaming = _slack.State == SlackDeliveryState.Streaming;
                if (replaced || pending is null || streaming && now - _slack.StreamStartedAt >= options.StreamSwitch
                    || _characters + pending.Length + (streaming || !InChannel ? 0 : Header().Length) >= options.StreamSwitchCharacters)
                {
                    await SwitchAsync(tools, cancellationToken);
                    continue;
                }

                if (ended) return await FinishStreamAsync(pending, tools, cancellationToken);
                var changes = Changes(tools);
                if (now < nextAppend || pending.Length == 0 && changes.Count == 0 && (streaming || !InChannel)) continue;

                // The stream starts with the requester in channels, then appends the new text and task updates.
                var content = new SlackStreamContent
                {
                    Markdown = streaming ? pending : (InChannel ? Header() : "") + pending, Tasks = changes, PlanTitle = changes.Count > 0 && !_planTitled ? PlanTitle : null
                };
                try
                {
                    if (streaming) await AppendAsync(content, cancellationToken);
                    else await StartAsync(content, cancellationToken);
                    _streamed = text;
                    _planTitled |= content.PlanTitle is not null;
                    foreach (var task in changes) _sentTasks[task.Id] = task.State;
                    nextAppend = time.GetUtcNow() + interval;
                }
                catch (SlackCallFailure failure) when (failure.ErrorCode == SlackCallFailure.RateLimited)
                {
                    interval *= 2;
                    nextAppend = time.GetUtcNow() + Max(interval, failure.RetryAfter ?? TimeSpan.Zero);
                    logger.LogInformation("Slack rate limited the stream of run {RunId}; the next append follows in {Interval}.", _runId, nextAppend - now);
                }
                catch (SlackCallFailure failure) when (!failure.TokenRejected)
                {
                    // Refused, or not confirmed and possibly applied: the stream cannot be continued reliably.
                    logger.LogInformation("The stream of run {RunId} failed ({ErrorCode}); the answer continues below it.", _runId, failure.ErrorCode);
                    await SwitchAsync(tools, cancellationToken);
                }
                continue;
            }

            // The progress message shows the final states at the end, and otherwise follows the tool calls.
            if (ended) return await FinishProgressAsync(tools, cancellationToken);
            if (toolsVersion == updatedTools || now < _nextUpdate) continue;
            if (await UpdateProgressAsync(ProgressText, tools, cancellationToken)) updatedTools = toolsVersion;
        }
    }

    // Starting commits before the call, so a takeover knows a stream may exist; its timestamp commits before the next call.
    private async Task StartAsync(SlackStreamContent content, CancellationToken cancellationToken)
    {
        if (_slack.State != SlackDeliveryState.Starting) await CommitAsync(x => x.State = SlackDeliveryState.Starting, cancellationToken);
        var token = await TokenAsync(cancellationToken);
        var ts = await slack.StartStreamAsync(token, _delivery.ExternalChannelId, _delivery.ExternalThreadId, _slack.RecipientUserId, _slack.RecipientTeamId,
            content, SendSteps.Uncancelled);
        _characters = content.Markdown.Length;
        await CommitAsync(x => (x.State, x.StreamTimestamp, x.StreamStartedAt) = (SlackDeliveryState.Streaming, ts, time.GetUtcNow()), SendSteps.Uncancelled,
            whenWithdrawn: true);
    }

    private async Task AppendAsync(SlackStreamContent content, CancellationToken cancellationToken)
    {
        var token = await TokenAsync(cancellationToken);
        await slack.AppendStreamAsync(token, _delivery.ExternalChannelId, _slack.StreamTimestamp!, content, cancellationToken);
        _characters += content.Markdown.Length;
    }

    // Once per delivery: the stream ends with its open tasks closed and a note, the session stays processing, and the run continues in a
    // progress message whose timestamp commits before the next call.
    private async Task SwitchAsync(IReadOnlyList<SlackTask> tools, CancellationToken cancellationToken)
    {
        if (_slack is { State: SlackDeliveryState.Streaming, StreamTimestamp: { } ts })
        {
            var open = tools.Where(x => _sentTasks.TryGetValue(x.Id, out var sent) && sent is SlackTaskState.Pending or SlackTaskState.InProgress)
                .Select(x => x with { State = SlackTaskState.Complete, Details = ContinuesBelow }).ToList();
            await BestEffortAsync(token => slack.StopStreamAsync(token, _delivery.ExternalChannelId, ts, new() { Markdown = "\n\n" + ContinuesBelow, Tasks = open },
                SlackSessionStatus.Processing, cancellationToken), "stop the stream before the progress message", cancellationToken);
        }
        var progress = await SendAsync(token => slack.PostMessageAsync(token, _delivery.ExternalChannelId, _delivery.ExternalThreadId, ProgressText, PlanTitle,
            Plan(tools, null), SendSteps.Uncancelled), cancellationToken);
        _nextUpdate = time.GetUtcNow() + options.Update;
        await CommitAsync(x => (x.State, x.ProgressTimestamp, x.SessionStatus, x.SessionStatusAt) =
            (SlackDeliveryState.Progress, progress, SlackSessionState.Processing, time.GetUtcNow()), SendSteps.Uncancelled, whenWithdrawn: true);
    }

    // Replaces the progress message's content, at most once per update interval; whether Slack accepted it.
    private async Task<bool> UpdateProgressAsync(string markdown, IReadOnlyList<SlackTask> plan, CancellationToken cancellationToken)
    {
        if (_nextUpdate > time.GetUtcNow()) await Task.Delay(_nextUpdate - time.GetUtcNow(), time, cancellationToken);
        try
        {
            await SendAsync(token => slack.UpdateMessageAsync(token, _delivery.ExternalChannelId, _slack.ProgressTimestamp!, markdown, PlanTitle, plan,
                cancellationToken), cancellationToken);
            _nextUpdate = time.GetUtcNow() + options.Update;
            return true;
        }
        catch (SlackCallFailure failure) when (!failure.TokenRejected)
        {
            _nextUpdate = time.GetUtcNow() + Max(options.Update, failure.RetryAfter ?? TimeSpan.Zero);
            logger.LogInformation("The progress message of run {RunId} was not updated ({ErrorCode}).", _runId, failure.ErrorCode);
            return false;
        }
    }

    // Each finishing step returns whether the reader was shown answer text.
    private async Task<bool> FinishStreamAsync(string pending, IReadOnlyList<SlackTask> tools, CancellationToken cancellationToken)
    {
        var final = await FinalAsync(cancellationToken);
        // A stored answer other than the text streamed, which then holds the text of earlier steps, replaces the stream once it stopped. Without
        // a stored answer the streamed text stays, with the run's outcome.
        if (_slack.State == SlackDeliveryState.Streaming && final.Answer.Length > 0
            && !string.Equals(_streamed + pending, AnswerMarkdown.Links(final.Answer), StringComparison.Ordinal))
        {
            await CommitAsync(x => x.State = SlackDeliveryState.Stopped, cancellationToken);
            return await FinishStoppedAsync(final, cancellationToken);
        }

        var (outcome, answered) = Outcome(_watch.Run.Outcome, _streamed.Length + pending.Length > 0);
        var stopped = false;
        if (_slack is { State: SlackDeliveryState.Streaming, StreamTimestamp: { } ts })
        {
            var closing = Changes(Plan(tools, Closed()));
            var content = new SlackStreamContent
            {
                Markdown = pending + (outcome is null ? "" : (answered ? "\n\n" : "") + outcome), Tasks = closing,
                PlanTitle = closing.Count > 0 && !_planTitled ? PlanTitle : null
            };
            try
            {
                await SendAsync(token => slack.StopStreamAsync(token, _delivery.ExternalChannelId, ts, content, SlackSessionStatus.Active, cancellationToken,
                    final.Sources), cancellationToken);
                stopped = true;
            }
            catch (SlackCallFailure failure) when (!failure.TokenRejected && !failure.Transient)
            {
                logger.LogInformation("The stream of run {RunId} did not stop ({ErrorCode}); the answer follows as a message.", _runId, failure.ErrorCode);
            }
        }

        if (!stopped)
        {
            answered = await PostAnswerAsync(final, cancellationToken);
            await SetStatusAsync(SlackSessionStatus.Active, cancellationToken);
        }
        await CommitAsync(x => (x.SessionStatus, x.SessionStatusAt) = (SlackSessionState.Active, time.GetUtcNow()), cancellationToken, whenWithdrawn: true);
        return answered;
    }

    private async Task<bool> FinishProgressAsync(IReadOnlyList<SlackTask> tools, CancellationToken cancellationToken)
    {
        var final = await FinalAsync(cancellationToken);
        await UpdateProgressAsync(RelayOutcome.Completed(_watch.Run.Outcome) ? "Done. The answer is below." : "Ended. Details are below.", Plan(tools, Closed()), cancellationToken);
        var answered = await PostAnswerAsync(final, cancellationToken);
        await SetStatusAsync(SlackSessionStatus.Active, cancellationToken);
        await CommitAsync(x => (x.SessionStatus, x.SessionStatusAt) = (SlackSessionState.Active, time.GetUtcNow()), cancellationToken, whenWithdrawn: true);
        return answered;
    }

    // The answer, or the run's outcome when it wrote none, in messages within Slack's limit, the last with the sources; the outcome follows an
    // answer that did not complete. Each message commits before the next one is posted, and each file of a message is uploaded after it and
    // commits its ID, so a takeover continues where the answer stopped; a message or file and its commit are not cancelled. Whether the
    // messages hold answer text.
    private async Task<bool> PostAnswerAsync(FinalAnswer final, CancellationToken cancellationToken)
    {
        var (messages, answered) = AnswerMessages(final);
        for (var i = 0; i < messages.Count; i++)
        {
            if (i >= _slack.AnswerMessages)
            {
                var sources = i == messages.Count - 1 ? final.Sources : [];
                await SendAsync(token => slack.PostMessageAsync(token, _delivery.ExternalChannelId, _delivery.ExternalThreadId, messages[i].Markdown, null, [],
                    SendSteps.Uncancelled, sources), cancellationToken);
                var posted = i + 1;
                await CommitAsync(x => x.AnswerMessages = posted, SendSteps.Uncancelled);
            }
            foreach (var file in messages[i].Replaced) await UploadAsync(file, cancellationToken);
        }
        return answered;
    }

    // The answer in messages within Slack's limit, the run's outcome after it or in place of it, and whether they hold answer text.
    private (List<AnswerMessage> Messages, bool Answered) AnswerMessages(FinalAnswer final)
    {
        List<AnswerMessage> messages = [.. AnswerSplit.Split(AnswerMarkdown.Links(final.Answer), options.MessageCharacters, x => x.Length, x => Note(x.FileName))];
        var (outcome, answered) = Outcome(_watch.Run.Outcome, messages.Count > 0);
        if (outcome is not null)
        {
            if (answered && messages[^1].Markdown.Length + 2 + outcome.Length <= options.MessageCharacters)
                messages[^1] = messages[^1] with { Markdown = messages[^1].Markdown + "\n\n" + outcome };
            else messages.Add(new() { Markdown = outcome });
        }
        return (messages, answered);
    }

    // The stopped stream becomes the run's plan, its stored tool calls with the text of each earlier step under the task it led to, and the
    // answer with its sources, as Web shows the answer apart from its steps. An answer that needs more than one message, or a file, follows
    // below a summary, as after a progress message. Replacing the stream again repeats the same content, so a takeover finishes it.
    private async Task<bool> FinishStoppedAsync(FinalAnswer final, CancellationToken cancellationToken)
    {
        var ts = _slack.StreamTimestamp!;
        await BestEffortAsync(token => slack.StopStreamAsync(token, _delivery.ExternalChannelId, ts, new(), SlackSessionStatus.Processing, cancellationToken),
            "stop the stream its answer replaces", cancellationToken);

        var header = InChannel ? Header() : "";
        var plan = Plan([.. final.Tools.Select(x => new SlackTask
        {
            Id = x.ToolInvocationId.ToString("N"), Title = RelayRun.Title(x.Name),
            State = x.State switch { AiRunToolState.Completed => SlackTaskState.Complete, AiRunToolState.Failed => SlackTaskState.Error, _ => SlackTaskState.InProgress }
        })], Closed());

        var (messages, answered) = AnswerMessages(final);
        if (messages is [{ Replaced.Count: 0 } only] && header.Length + only.Markdown.Length <= options.MessageCharacters)
        {
            var markdown = header + only.Markdown;
            await SendAsync(token => slack.UpdateMessageAsync(token, _delivery.ExternalChannelId, ts, markdown, PlanTitle,
                Noted(plan, final.Notes, options.MessageCharacters - markdown.Length), cancellationToken, final.Sources), cancellationToken);
        }
        else
        {
            var summary = header + (RelayOutcome.Completed(_watch.Run.Outcome) ? "Done. The answer is below." : "Ended. Details are below.");
            await SendAsync(token => slack.UpdateMessageAsync(token, _delivery.ExternalChannelId, ts, summary, PlanTitle,
                Noted(plan, final.Notes, options.MessageCharacters - summary.Length), cancellationToken), cancellationToken);
            await PostAnswerAsync(final, cancellationToken);
        }

        await SetStatusAsync(SlackSessionStatus.Active, cancellationToken);
        await CommitAsync(x => (x.SessionStatus, x.SessionStatusAt) = (SlackSessionState.Active, time.GetUtcNow()), cancellationToken, whenWithdrawn: true);
        return answered;
    }

    // The plan with step notes as the details of their tasks, in step order, within the characters a message has left; a note that does not fit
    // whole is cut, and later ones are left out.
    private static List<SlackTask> Noted(List<SlackTask> plan, IReadOnlyList<(string TaskId, string Text)> notes, int characters)
    {
        foreach (var (task, text) in notes)
        {
            var index = plan.FindIndex(x => x.Id == task);
            if (index < 0) continue;
            if (characters <= 1) break;
            var note = text.Length <= characters ? text : text[..(characters - 1)] + "…";
            plan[index] = plan[index] with { Details = note };
            characters -= note.Length;
        }
        return plan;
    }

    // The note in place of a block uploaded as a file.
    private string Note(string fileName) =>
        $"_This part is too long for a Slack message, so it's attached below as {fileName}. The whole answer is in [Corfedo]({Thread()})._";

    // Uploads a file of the answer unless a delivery of the run already recorded it; its file ID commits under the lease. A file whose commit
    // was lost is uploaded again.
    private async Task UploadAsync(ReplacedBlock file, CancellationToken cancellationToken)
    {
        var key = UploadKey(file.Number);
        if (await destination.InvokeSystemAsync(new ReadSlackDeliveryUpload { TenantId = _delivery.TenantId, RunId = _runId, IdempotencyKey = key }, cancellationToken))
            return;
        var content = Encoding.UTF8.GetBytes(file.Content);
        var id = await SendAsync(token => slack.UploadFileAsync(token, _delivery.ExternalChannelId, _delivery.ExternalThreadId, file.FileName, file.FileName,
            content, SendSteps.Uncancelled), cancellationToken);
        await CommitAsync(_ => { }, SendSteps.Uncancelled, upload: new() { IdempotencyKey = key, ExternalFileId = id });
    }

    /// <summary>The idempotency key of an answer's file by its position in the answer.</summary>
    public static string UploadKey(int number) => "answer-file-" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private sealed record FinalAnswer
    {
        public required string Answer { get; init; }
        public required IReadOnlyList<SlackSource> Sources { get; init; }
        /// <summary>The run's tool calls in the order of its steps.</summary>
        public required IReadOnlyList<AiRunTool> Tools { get; init; }
        /// <summary>The text of each earlier step, by the task of the first tool call it led to, in step order.</summary>
        public required IReadOnlyList<(string TaskId, string Text)> Notes { get; init; }
    }

    // The run's stored answer and its cited sources, from its conversation as the requester reads it through the installation
    // (RelayFinalAnswer).
    private async Task<FinalAnswer> FinalAsync(CancellationToken cancellationToken)
    {
        var run = await RelayFinalAnswer.ReadAsync(runs, Actor(), _delivery.ConversationId, _runId, logger, cancellationToken);
        var answer = run.Answer ?? "";
        return new()
        {
            Answer = answer, Tools = run.Tools, Notes = Notes(run),
            Sources = [.. AnswerSources.Build(AnswerMarkdown.Citations(answer), run.Evidence, _origin, _delivery.ConversationId).Select(x => new SlackSource
            {
                Index = x.Index, Text = x.Text, Url = x.Url, Repository = x.Repository, Path = x.Path, Lines = x.Lines
            })]
        };
    }

    // A step's text precedes its tool calls; the text of steps that called none joins the next step's.
    private static List<(string TaskId, string Text)> Notes(AiConversationRun run)
    {
        var tools = run.Tools.OrderBy(x => x.StartedAt).ToList();
        return [.. run.Steps.OrderBy(x => x.StepNumber)
            .Select(step => (Tool: tools.FirstOrDefault(x => x.StepNumber >= step.StepNumber), Text: AnswerMarkdown.Links(step.Text).Trim()))
            .Where(x => x.Tool is not null && x.Text.Length > 0)
            .GroupBy(x => x.Tool!.ToolInvocationId)
            .Select(x => (x.Key.ToString("N"), string.Join("\n\n", x.Select(y => y.Text))))];
    }

    // The text Slack's link rules settle on: all of it once the run ended, otherwise as far as no construct is still open.
    private static string Settled(string text, bool ended) => AnswerMarkdown.Links(ended ? text : text[..AnswerMarkdown.Settled(text)]);

    private string Thread() => new Uri(_origin, "threads/" + _delivery.ConversationId.ToString("D")).AbsoluteUri;

    // A delivery that fails: a known stream stops, a progress message shows that the run ended, the thread is told that the answer could not
    // be delivered and the session becomes active, as far as Slack accepts it. The thread is told at most once per run: a takeover of the
    // failed delivery finds the claim and posts nothing more.
    private async Task NotifyUndeliveredAsync(CancellationToken cancellationToken)
    {
        if (_slack is { State: SlackDeliveryState.Streaming, StreamTimestamp: { } ts })
            await QuietlyAsync(token => slack.StopStreamAsync(token, _delivery.ExternalChannelId, ts, new(), SlackSessionStatus.Active, cancellationToken),
                "stop the stream of an undelivered answer", cancellationToken);

        if (_slack is { State: SlackDeliveryState.Progress, ProgressTimestamp: { } progress })
        {
            IReadOnlyList<SlackTask> tools;
            lock (_watch.Run) tools = Tasks(_watch.Run.Tools());
            await QuietlyAsync(token => slack.UpdateMessageAsync(token, _delivery.ExternalChannelId, progress, "Ended. Details are below.", PlanTitle,
                Plan(tools, SlackTaskState.Error), cancellationToken), "close the progress message of an undelivered answer", cancellationToken);
        }

        await QuietlyAsync(token => SlackSends.AtMostOnceAsync(destination, logger, _delivery.TenantId, _runId, SendSteps.Undelivered,
            send => slack.PostMessageAsync(token, _delivery.ExternalChannelId, _delivery.ExternalThreadId, Undelivered, null, [], send)),
            "post that the answer could not be delivered", cancellationToken);

        // A delivery whose first status never got through creates the session here with its title; without the initiator, which may be why
        // that status failed.
        await QuietlyAsync(token => slack.SetSessionStatusAsync(token, _delivery.ExternalChannelId, _delivery.ExternalThreadId, SlackSessionStatus.Active,
            _slack.Title, null, cancellationToken), "end the session of an undelivered answer", cancellationToken);
    }

    // A withdrawn delivery: an answer in progress (a stream, a progress message, or a stopped stream whose answer was being posted) closes with
    // the note, open tasks as errors, and the session becomes active, each as far as Slack accepts it. The note after a stopped stream is a
    // new message, posted at most once per run.
    private async Task CloseWithdrawnAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SlackTask> tools;
        lock (_watch.Run) tools = Tasks(_watch.Run.Tools());
        var (channel, thread) = (_delivery.ExternalChannelId, _delivery.ExternalThreadId);

        switch (_slack)
        {
            case { State: SlackDeliveryState.Streaming, StreamTimestamp: { } ts }:
                var open = tools.Where(x => _sentTasks.TryGetValue(x.Id, out var sent) && sent is SlackTaskState.Pending or SlackTaskState.InProgress)
                    .Select(x => x with { State = SlackTaskState.Error }).ToList();
                await QuietlyAsync(token => slack.StopStreamAsync(token, channel, ts, new() { Markdown = "\n\n" + DeletedNote, Tasks = open }, SlackSessionStatus.Active,
                    cancellationToken), "stop the stream of a withdrawn answer", cancellationToken);
                return;
            case { State: SlackDeliveryState.Progress, ProgressTimestamp: { } progress }:
                await QuietlyAsync(token => slack.UpdateMessageAsync(token, channel, progress, DeletedNote, PlanTitle, Plan(tools, SlackTaskState.Error),
                    cancellationToken), "close the progress message of a withdrawn answer", cancellationToken);
                break;
            case { State: SlackDeliveryState.Stopped }:
                await QuietlyAsync(token => SlackSends.AtMostOnceAsync(destination, logger, _delivery.TenantId, _runId, SendSteps.Withdrawn,
                    send => slack.PostMessageAsync(token, channel, thread, DeletedNote, null, [], send)), "post that the answer was withdrawn", cancellationToken);
                break;
        }

        if (_slack.SessionStatus is SlackSessionState.Processing or SlackSessionState.Suspended)
            await QuietlyAsync(token => slack.SetSessionStatusAsync(token, channel, thread, SlackSessionStatus.Active, null, null, cancellationToken),
                "end the session of a withdrawn answer", cancellationToken);
    }

    // Asks AI API to cancel a run whose answer can no longer be delivered, as its requester; a refusal leaves the run to end by itself.
    private async Task CancelRunAsync(CancellationToken cancellationToken)
    {
        lock (_watch.Run) if (_watch.Run.Ended) return;
        try { await runs.CancelAsync(Actor(), _runId, cancellationToken); }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(error, "Run {RunId}, whose answer could not be delivered, was not cancelled.", _runId);
        }
    }

    private async Task QuietlyAsync(Func<string, Task> call, string what, CancellationToken cancellationToken)
    {
        try { await call(await TokenAsync(cancellationToken)); }
        catch (Exception error) when (error is SlackCallFailure or RelayInstallationInactive)
        {
            logger.LogInformation("Slack did not {What} for run {RunId} ({ErrorCode}).", what, _runId, (error as SlackCallFailure)?.ErrorCode ?? IntegrationErrorCodes.InstallationInactive);
        }
    }

    // The session status changes at most once per status interval; processing is sent again every refresh interval while the run lasts.
    private async Task StatusAsync(SlackSessionState wanted, CancellationToken cancellationToken)
    {
        var since = time.GetUtcNow() - (_slack.SessionStatusAt ?? DateTimeOffset.MinValue);
        if (wanted == _slack.SessionStatus ? wanted != SlackSessionState.Processing || since < options.StatusRefresh : since < options.Status) return;
        try
        {
            var token = await TokenAsync(cancellationToken);
            await slack.SetSessionStatusAsync(token, _delivery.ExternalChannelId, _delivery.ExternalThreadId,
                wanted == SlackSessionState.Suspended ? SlackSessionStatus.Suspended : SlackSessionStatus.Processing, null, null, cancellationToken);
        }
        catch (SlackCallFailure failure) when (!failure.TokenRejected)
        {
            logger.LogInformation("The session status of run {RunId} was not set ({ErrorCode}).", _runId, failure.ErrorCode);
            return;
        }
        await CommitAsync(x => (x.SessionStatus, x.SessionStatusAt) = (wanted, time.GetUtcNow()), cancellationToken);
    }

    private Task SetStatusAsync(SlackSessionStatus status, CancellationToken cancellationToken) =>
        SendAsync(token => slack.SetSessionStatusAsync(token, _delivery.ExternalChannelId, _delivery.ExternalThreadId, status, null, null, cancellationToken),
            cancellationToken);

    // Task updates not sent yet in their current state.
    private List<SlackTask> Changes(IReadOnlyList<SlackTask> tools) =>
        [.. tools.Where(x => !_sentTasks.TryGetValue(x.Id, out var sent) || sent != x.State)];

    // The plan of a progress message: the run's latest tool calls, open ones closed in the given state at the end.
    private static List<SlackTask> Plan(IReadOnlyList<SlackTask> tools, SlackTaskState? close) =>
        [.. tools.TakeLast(PlanTasks).Select(x => close is { } state && x.State is SlackTaskState.Pending or SlackTaskState.InProgress ? x with { State = state } : x)];

    private SlackTaskState Closed() => RelayOutcome.Completed(_watch.Run.Outcome) ? SlackTaskState.Complete : SlackTaskState.Error;

    // What a reader is told about the run's outcome, after its answer text or in place of it.
    private static (string? Text, bool Answered) Outcome(AiRunOutcome? outcome, bool answered) => (RelayOutcome.Ending(outcome) switch
    {
        IntegrationRunEnding.Completed => answered ? null : "I finished without an answer to show.",
        IntegrationRunEnding.Stopped => answered ? "_Stopped before the answer was complete._" : "Stopped before I could answer.",
        IntegrationRunEnding.LimitReached =>
            answered ? "_I stopped because a limit was reached._" : "I stopped because a limit was reached before I could answer.",
        _ => answered ? "_Something went wrong before the answer was complete._" : "Something went wrong and I couldn't answer. Try asking again."
    }, answered);

    // In channels the stream names whose access answers.
    private string Header() => $"Requested by <@{_slack.RecipientUserId}>, answered with <@{_slack.RecipientUserId}>'s access.\n\n";

    // A call that must succeed: rate limits and other transient failures are retried after Retry-After or a growing pause. A response lost
    // in transit is retried as well, so a message may be posted twice rather than not at all: every call it makes is an at-least-once create
    // (the progress message, an answer message, a file) or repeats freely (an edit, the stop of a known stream).
    private async Task<T> SendAsync<T>(Func<string, Task<T>> call, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var token = await TokenAsync(cancellationToken);
            try { return await call(token); }
            catch (SlackCallFailure failure) when (failure.Transient && attempt < Attempts)
            {
                await Task.Delay(failure.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), time, cancellationToken);
            }
        }
    }

    private async Task SendAsync(Func<string, Task> call, CancellationToken cancellationToken) =>
        await SendAsync(async token => { await call(token); return true; }, cancellationToken);

    private async Task BestEffortAsync(Func<string, Task> call, string what, CancellationToken cancellationToken)
    {
        try { await call(await TokenAsync(cancellationToken)); }
        catch (SlackCallFailure failure) when (!failure.TokenRejected)
        {
            logger.LogInformation("Slack did not {What} for run {RunId} ({ErrorCode}).", what, _runId, failure.ErrorCode);
        }
    }

    // The bot token of the installation as it is now; an installation that is no longer eligible ends the delivery.
    private async Task<string> TokenAsync(CancellationToken cancellationToken) =>
        (await credentials.EligibleAsync(_delivery.TenantId, _delivery.InstallationId, cancellationToken))?.BotToken ?? throw new RelayInstallationInactive();

    private IntegrationActor Actor() => SlackInbound.Actor(_delivery.TenantId, _delivery.InstallationId, _delivery.ActorId);

    // Commits a change of the Slack delivery, with the cursor, the stream's characters and optionally an uploaded file,
    // while the lease is held and, unless whenWithdrawn, its conversation was not deleted; the in-memory copy follows. A commit when withdrawn
    // records what Slack already shows (a new stream or progress message, an answer shown in full), and the delivery closes at its next step.
    private async Task CommitAsync(Action<SlackDelivery> change, CancellationToken cancellationToken, bool whenWithdrawn = false,
        SlackDeliveryUpload? upload = null)
    {
        var next = new SlackDelivery();
        SlackDeliveryProgress.Of(_slack).ApplyTo(next);
        change(next);

        var hold = await destination.InvokeSystemAsync(new CommitSlackDelivery
        {
            TenantId = _delivery.TenantId, Lease = lease, Cursor = _watch.Cursor, StreamedCharacters = _characters, Progress = SlackDeliveryProgress.Of(next),
            WhenWithdrawn = whenWithdrawn, Upload = upload
        }, cancellationToken);
        if (hold == DeliveryHold.Lost) throw new DeliveryLeaseLost($"The delivery of run {_runId} is no longer held by this relay.");
        if (hold == DeliveryHold.Withdrawn && !whenWithdrawn) throw new RelayConversationDeleted();
        change(_slack);
        if (hold == DeliveryHold.Withdrawn) Withdraw();
    }

    // Commits the cursor and the stream's characters; whether the lease still holds the delivery and whether it was withdrawn.
    private async Task<DeliveryHold> HoldAsync(CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new CommitSlackDelivery
        {
            TenantId = _delivery.TenantId, Lease = lease, Cursor = _watch.Cursor, StreamedCharacters = _characters, WhenWithdrawn = true
        }, cancellationToken);

    // Every progress interval while the answer is delivered, commits a cursor or stream that moved on; a withdrawal it sees closes the delivery.
    private async Task RecordProgressAsync(CancellationToken cancellationToken)
    {
        var recorded = (_watch.Cursor, _characters);
        try
        {
            while (true)
            {
                await Task.Delay(relay.Progress, time, cancellationToken);
                var current = (_watch.Cursor, _characters);
                if (current == recorded) continue;
                try
                {
                    var hold = await HoldAsync(cancellationToken);
                    if (hold == DeliveryHold.Lost) return;
                    recorded = current;
                    if (hold == DeliveryHold.Withdrawn) Withdraw();
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    logger.LogWarning(error, "The progress of run {RunId}'s delivery was not recorded; it is recorded at the next interval.", _runId);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private IntegrationSessionKey Session() => new()
    {
        TenantId = _delivery.TenantId, InstallationId = _delivery.InstallationId, ChannelId = _delivery.ExternalChannelId, ThreadId = _delivery.ExternalThreadId
    };

    // A recorded error code: the provider's, within the column's length.
    private static string Code(string code) => code.Length is > 0 and <= 64 ? code : code.Length == 0 ? IntegrationErrorCodes.Unexpected : code[..64];

    private static TimeSpan Max(TimeSpan first, TimeSpan second) => first > second ? first : second;

    // The run's tool calls as Slack tasks.
    private static List<SlackTask> Tasks(IReadOnlyList<RelayTool> tools) => [.. tools.Select(x => new SlackTask
    {
        Id = x.Id, Title = x.Title,
        State = x.State switch { RelayToolState.InProgress => SlackTaskState.InProgress, RelayToolState.Complete => SlackTaskState.Complete, _ => SlackTaskState.Error }
    })];
}
