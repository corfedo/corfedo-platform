using System.Net;
using System.Text.RegularExpressions;
using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Deliveries.Answer;
using Corfedo.Channel.Integrations.Deliveries.Relay;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Channel.Integrations.Teams.Credentials;
using Corfedo.Channel.Integrations.Teams.Inbound;
using Corfedo.Channel.Integrations.Teams.Relay.Answer;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Snapshots;
using Corfedo.Work;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;

namespace Corfedo.Channel.Integrations.Teams.Relay;

/// <summary>
/// Carries one run's answer to its Teams conversation while this process holds the delivery's lease (<see cref="DeliveryHandler"/>). Every
/// database change is a system operation that guards the lease, so a holder that lost it changes nothing. It reads the run with a watch as its
/// requester through the installation, checks before every call that the installation is still eligible and takes the app's token as it is
/// then (<see cref="TeamsAppTokens"/>), so a replaced credential applies to the next call. Its requests are at least
/// <see cref="TeamsRelayOptions.Interval"/> apart and wait for a <c>Retry-After</c>. A channel thread, a group chat, a Copilot conversation and
/// a personal chat answered at its top level have one delivery at a time, so this is the conversation's send queue. The threads of a personal
/// chat are answered side by side: their deliveries share Teams' request limit for the chat, and each paces its own requests.
/// <list type="number">
/// <item>A personal chat thread shows nothing of a stream in the chat until its final message, so its answer has no stream and no stop
/// control: as soon as the run can be read, the relay posts a progress message into the thread, where the chat shows it as a reply under
/// the question, and the answer follows as messages in the thread. A thread Teams refuses, or whose top-level message Teams no longer has,
/// fails the delivery; a question the person deleted keeps its thread, which takes the answer. The items below describe every other
/// conversation; a personal chat thread shares the progress message, the answer's messages and the end.</item>
/// <item>As soon as the run can be read, a stream opens with an informative update, the requester's sign that the question arrived. The
/// stream carries only informative updates, at most once per interval, the interval doubled after a <c>429</c>, and an unchanged one again
/// after <see cref="TeamsRelayOptions.StreamRepeat"/>: the current tool call or subagent, otherwise the latest paragraph of a step the run
/// continued after with tool calls, shortened. That text is not part of the answer, and the step being written may be the answer; Teams stops
/// showing informative updates once a stream carries text, so no text streams.</item>
/// <item>A stream near Teams' time limit and a stream Teams does not accept switch once to the long run: the stream ends with a note that the
/// answer continues below, and a progress message says that the run is still working.</item>
/// <item>A progress message shows one line, the stream's informative update, edited as it changes. Teams notifies no one of an edit, so the
/// answer is never an edit: it follows as new messages, and the progress message is deleted after them, which leaves no trace in the chat.
/// One Teams does not delete says that the run ended.</item>
/// <item>At the end the relay reads the run's stored answer and its evidence from its conversation, as Web does. The answer, or the run's
/// outcome when it wrote none, is split into messages of at most <see cref="TeamsRelayOptions.MessageBytes"/> (<see cref="TeamsAnswer"/>):
/// the first is the stream's final message, the rest follow as messages; after a long run every message follows the progress message. In group chats and channels the answer names the requester whose access answers. Each message carries its citations
/// and the AI label; one Teams rejects with them is sent again without them.</item>
/// <item>A stream the user stopped (any member of a group chat or channel can) cancels the run as its requester; nothing more is sent, and the
/// delivery ends once the run ended.</item>
/// </list>
/// What a takeover depends on commits before the next Teams call: <c>Starting</c> before a stream opens or a thread's progress message is
/// posted, its ID after, the switch to the long run with the progress message's ID, each answer message and the end; the stream's sequence
/// commits with the cursor every progress interval, and the progress message is deleted before the end commits, so a takeover deletes it again. A takeover continues a known stream with a sequence far enough above the committed one to
/// be above every request the previous holder sent; a stream that is not known opens again, and a thread's progress message that is not
/// known is posted again.
/// <para>
/// Failures follow the Slack relay (<see cref="IntegrationRelayOptions.MaximumFailures"/>, <see cref="IntegrationRelayOptions.BackoffAfter"/>):
/// a failure that cannot succeed when repeated, or the last one, fails the delivery. The conversation is told that the answer could not be
/// delivered, as far as Teams accepts it, unless the installation is no longer eligible, the app has no token, or Teams says that the agent was
/// removed from the conversation, blocked or disabled; a removal from a group chat or team is recorded, which withdraws its deliveries. A run
/// still in progress is cancelled, and the delivery ends as failed with Teams' or Entra's code. A delivery whose conversation was deleted
/// closes what it shows with a note and ends as withdrawn.
/// </para>
/// </summary>
public sealed partial class TeamsRelayDelivery(Lease<Guid> lease, DeliveryRecord record, IntegrationRelayOptions relay, TeamsRelayOptions options, TeamsConnector teams,
    TeamsAppTokens tokens, IIntegrationAgentRuns runs, OperationInvoker destination, SnapshotStore<Guid, IntegrationCredential> credentials, HostingOptions hosting,
    TimeProvider time, ILogger logger) : IProviderDelivery
{
    public const string Working = "Working on it…", ContinuesBelow = "The answer continues below.";
    public const string TakingLonger = "This is taking a while. The answer continues below.";
    public const string ProgressText = "Still working on this. The answer will appear below when it's ready.";
    public const string Done = "Done.", Ended = "Ended.";
    public const string Undelivered = "Sorry, I couldn't deliver this answer. Try asking again.";
    public const string DeletedNote = "_Stopped because this conversation was deleted in Corfedo. Your next message starts a new conversation._";
    private const int Attempts = 5, InformativeCharacters = 160;

    private RelayRunWatch _watch = null!;
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly IntegrationDelivery _delivery = record.Delivery;
    private readonly Uri _origin = hosting.WorkspaceOrigin(record.WorkspaceSlug);
    private readonly Guid _runId = lease.Key;
    private TeamsDelivery _teams = null!;
    private Guid _appId;
    private volatile bool _withdrawn;
    private bool _removed;
    private int _refusedTokens;
    private volatile int _sequence;
    // The informative update the open stream shows; null when not known, as after a takeover.
    private string? _informative;
    // The line the progress message shows; null when not known, as after a takeover.
    private string? _progressShown;
    private TimeSpan _streamInterval = options.Interval;
    private DateTimeOffset _nextCall, _nextStream, _nextUpdate, _streamedAt;

    private bool InChannel => _teams.Kind is TeamsConversationKind.GroupChat or TeamsConversationKind.Channel;
    private Uri ServiceUrl => new(_teams.ServiceUrl);
    // A personal chat thread is named by its chat's ID, every other conversation by its conversation ID.
    private string Conversation => _delivery.ExternalChannelId;
    // The top-level message of a personal chat thread, which the delivery's messages are posted under; null for every other conversation.
    private string? ThreadRoot => _teams.Kind == TeamsConversationKind.Personal && _delivery.ExternalThreadId.Length > 0 ? _delivery.ExternalThreadId : null;

    /// <summary>Tells the delivery that its conversation was deleted; it closes at its next step.</summary>
    public void Withdraw()
    {
        _withdrawn = true;
        Changed();
    }

    /// <summary>
    /// Delivers the answer until the delivery ends, records a failed attempt that gives the delivery back, or the lease is lost
    /// (<see cref="DeliveryLeaseLost"/>). The cursor and the stream's sequence are committed every progress interval meanwhile.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _teams = await destination.InvokeSystemAsync(new ReadTeamsDelivery { TenantId = _delivery.TenantId, RunId = _runId }, cancellationToken);
        _sequence = _teams.StreamSequence;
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
        string? failed = null;
        var (notify, answered, withdrawn) = (true, false, _delivery.WithdrawnAt is not null);
        try
        {
            if (!withdrawn)
            {
                _appId = (await credentials.EligibleAsync(_delivery.TenantId, _delivery.InstallationId, cancellationToken) ?? throw new RelayInstallationInactive()).AppId;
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
        catch (TeamsRefusal refusal) when (refusal.Removed || refusal.Blocked)
        {
            logger.LogInformation("Teams refused the delivery of run {RunId} ({Code}): the agent can no longer post there; the delivery fails.", _runId, refusal.Code);
            if (refusal.Removed) await RecordRemovedAsync(cancellationToken);
            (failed, notify) = (Code(refusal), false);
        }
        catch (Exception error) when (error is TeamsAppUnavailable || error is TeamsEntraFailure entra && !Transient(entra))
        {
            logger.LogWarning("Teams app {AppId} has no token for the delivery of run {RunId} ({Code}); the delivery fails.", _appId, _runId, Code(error));
            (failed, notify) = (Code(error), false);
        }
        catch (TeamsRefusal refusal) when (!Transient(refusal))
        {
            logger.LogWarning(refusal, "Teams refused the delivery of run {RunId} ({Code}); the delivery fails.", _runId, refusal.Code);
            failed = Code(refusal);
        }
        catch (RelayRunUnreadable)
        {
            failed = IntegrationErrorCodes.RunUnreadable;
        }
        catch (Exception error) when (error is not DeliveryLeaseLost && !cancellationToken.IsCancellationRequested)
        {
            var code = Code(error);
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

        // A failure after the conversation was deleted, or after the agent was removed from it, is the withdrawal.
        if (failed is not null && await HoldAsync(cancellationToken) == DeliveryHold.Withdrawn) (failed, withdrawn) = (null, true);

        // The delivery ends as withdrawn, as failed, or with how its run ended.
        var session = Session();
        if (withdrawn)
        {
            logger.LogInformation("The conversation of run {RunId} was deleted or the agent removed from it; its delivery is withdrawn.", _runId);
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
            // A known stream continues: Teams may have accepted requests after the committed sequence.
            if (_teams.State == TeamsDeliveryState.Streaming) _sequence = _teams.StreamSequence + TakeoverGap();
            return await RelayAsync(cancellationToken);
        }
        finally
        {
            await watching.CancelAsync();
            try { await watch; }
            catch (OperationCanceledException) { }
        }
    }

    // The requests a holder may have sent after its last commit: one per interval for a progress interval and a lease.
    private int TakeoverGap() => (int)Math.Ceiling((relay.Progress + relay.Lease) / options.Interval) + 1;

    private void Changed()
    {
        if (_changed.CurrentCount == 0)
            try { _changed.Release(); }
            catch (SemaphoreFullException) { }
    }

    private async Task<bool> RelayAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await _changed.WaitAsync(options.Interval, cancellationToken);
            string text;
            IReadOnlyList<RelayTool> tools;
            bool ready, ended, unreadable, inactive;
            lock (_watch.Run)
            {
                (ready, ended, unreadable, inactive) = (_watch.Run.Ready, _watch.Run.Ended, _watch.Unreadable, _watch.Inactive);
                text = AnswerMarkdown.Links(_watch.Run.InterimText());
                tools = _watch.Run.Tools();
            }

            if (_withdrawn) throw new RelayConversationDeleted();
            if (inactive) throw new RelayInstallationInactive();
            if (unreadable) throw new RelayRunUnreadable();
            if (!ready) continue;

            var now = time.GetUtcNow();
            switch (_teams.State)
            {
                case TeamsDeliveryState.Finished:
                    if (ended) return await FinishedAsync(cancellationToken);
                    continue;
                case TeamsDeliveryState.LongRun:
                    if (ended) return await FinishLongRunAsync(cancellationToken);
                    var line = ProgressLine(tools, text);
                    if (line != _progressShown && now >= _nextUpdate && await UpdateProgressAsync(line, cancellationToken)) _progressShown = line;
                    continue;
            }

            // A stream that runs too long switches to a progress message.
            var streaming = _teams.State == TeamsDeliveryState.Streaming;
            if (streaming && !ended && now - _teams.StreamStartedAt >= options.StreamSwitch)
            {
                await SwitchAsync(TakingLonger, ProgressLine(tools, text), cancellationToken);
                continue;
            }

            // The answer, also after a takeover that finds some of its messages posted.
            if (ended) return await PostAnswerAsync(await FinalAsync(cancellationToken), cancellationToken);
            if (ThreadRoot is not null)
            {
                await OpenProgressAsync(ProgressLine(tools, text), cancellationToken);
                continue;
            }

            // The stream shows the run's progress at most once per stream interval.
            if (now < _nextStream) continue;
            var informative = Informative(tools, text);
            // A stop shows only as the refusal of the next stream request, and Copilot ends a stream that shows no update for 45 seconds,
            // so an unchanged one is repeated.
            if (streaming && informative == _informative && now - _streamedAt < options.StreamRepeat) continue;

            try
            {
                if (streaming) await UpdateStreamAsync(informative, cancellationToken);
                else await OpenStreamAsync(informative, cancellationToken);
                _streamedAt = time.GetUtcNow();
                _nextStream = _streamedAt + _streamInterval;
                _refusedTokens = 0;
            }
            catch (TeamsRefusal refusal) when (refusal.Unauthorized && ++_refusedTokens < Attempts)
            {
                // The token was dropped; the next request takes a new one.
                logger.LogInformation("Teams refused the app's token for the stream of run {RunId}; the next update takes a new one.", _runId);
            }
            catch (TeamsRefusal refusal) when (refusal.Status == HttpStatusCode.TooManyRequests)
            {
                _streamInterval *= 2;
                _nextStream = time.GetUtcNow() + Max(_streamInterval, refusal.RetryAfter ?? TimeSpan.Zero);
                _nextCall = Max(_nextCall, _nextStream);
                logger.LogInformation("Teams throttled the stream of run {RunId}; the next update follows in {Interval}.", _runId, _nextStream - now);
            }
            catch (TeamsRefusal refusal) when (StoppedByUser(refusal))
            {
                await StopAsync(cancellationToken);
            }
            catch (TeamsRefusal refusal) when (Declined(refusal))
            {
                // Refused to open, or the time limit: the stream cannot be continued.
                logger.LogInformation("Teams refused the stream of run {RunId} ({Code}: {Reason}); the answer continues below it.", _runId, refusal.Code, refusal.Reason);
                await SwitchAsync(ContinuesBelow, ProgressLine(tools, text), cancellationToken);
            }
        }
    }

    // Starting commits before the request, so a takeover knows a stream may exist; its ID commits before the next call.
    private async Task OpenStreamAsync(string informative, CancellationToken cancellationToken)
    {
        if (_teams.State != TeamsDeliveryState.Starting) await CommitAsync(x => x.State = TeamsDeliveryState.Starting, cancellationToken);
        var id = await CallAsync(access => teams.StreamAsync(access.Token, ServiceUrl, Conversation, _teams.RequestActivityId, null, 1, informative,
            Format, SendSteps.Uncancelled), cancellationToken);
        (_sequence, _informative) = (1, informative);
        await CommitAsync(x => (x.State, x.StreamId, x.StreamStartedAt) = (TeamsDeliveryState.Streaming, id, time.GetUtcNow()), SendSteps.Uncancelled, whenWithdrawn: true);
    }

    private async Task UpdateStreamAsync(string informative, CancellationToken cancellationToken)
    {
        var sequence = _sequence + 1;
        await CallAsync(access => teams.StreamAsync(access.Token, ServiceUrl, Conversation, _teams.RequestActivityId, _teams.StreamId, sequence,
            informative, Format, cancellationToken), cancellationToken);
        (_sequence, _informative) = (sequence, informative);
    }

    // A stream the user stopped: the run is cancelled as its requester, and nothing more is sent.
    private async Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("The stream of run {RunId} was stopped in Teams; the run is cancelled.", _runId);
        await CancelRunAsync(cancellationToken);
        await CommitAsync(x => x.State = TeamsDeliveryState.Finished, cancellationToken, whenWithdrawn: true);
    }

    // Once per delivery: a known stream ends with a note, and the run continues in a progress message, whose ID commits
    // before the next call. A stream the user stopped is not continued.
    private async Task SwitchAsync(string note, string progress, CancellationToken cancellationToken)
    {
        if (_teams is { State: TeamsDeliveryState.Streaming, StreamId: { } stream })
        {
            try { await SendAsync(access => teams.FinishStreamAsync(access.Token, ServiceUrl, Conversation, stream, Message(note), cancellationToken), cancellationToken); }
            catch (TeamsRefusal refusal) when (StoppedByUser(refusal))
            {
                await StopAsync(cancellationToken);
                return;
            }
            catch (TeamsRefusal refusal) when (Declined(refusal))
            {
                logger.LogInformation("Teams did not end the stream of run {RunId} before its progress message ({Code}).", _runId, refusal.Code);
            }
        }
        await PostProgressAsync(progress, cancellationToken);
    }

    // A personal chat thread's answer starts with its progress message. Starting commits before the post, so only the delivery's holder posts
    // it and a takeover knows that one may exist.
    private async Task OpenProgressAsync(string progress, CancellationToken cancellationToken)
    {
        if (_teams.State != TeamsDeliveryState.Starting) await CommitAsync(x => x.State = TeamsDeliveryState.Starting, cancellationToken);
        await PostProgressAsync(progress, cancellationToken);
    }

    // Posts the progress message; its ID commits before the next call.
    private async Task PostProgressAsync(string progress, CancellationToken cancellationToken)
    {
        var id = await SendAsync(access => PostAsync(access, Message(progress), SendSteps.Uncancelled), cancellationToken)
            ?? throw new TeamsRefusal(HttpStatusCode.OK, null, "Teams returned no ID for the progress message.", null);
        (_nextUpdate, _progressShown) = (time.GetUtcNow() + options.Update, progress);
        await CommitAsync(x => (x.State, x.ProgressMessageId) = (TeamsDeliveryState.LongRun, id), SendSteps.Uncancelled, whenWithdrawn: true);
    }

    // Replaces the progress message's text, at most once per update interval; whether Teams accepted it.
    private async Task<bool> UpdateProgressAsync(string text, CancellationToken cancellationToken)
    {
        if (_nextUpdate > time.GetUtcNow()) await Task.Delay(_nextUpdate - time.GetUtcNow(), time, cancellationToken);
        try
        {
            await SendAsync(access => teams.UpdateAsync(access.Token, ServiceUrl, Conversation, _teams.ProgressMessageId!, Message(text), false, cancellationToken),
                cancellationToken);
            _nextUpdate = time.GetUtcNow() + options.Update;
            return true;
        }
        catch (TeamsRefusal refusal) when (Declined(refusal))
        {
            _nextUpdate = time.GetUtcNow() + Max(options.Update, refusal.RetryAfter ?? TimeSpan.Zero);
            logger.LogInformation("The progress message of run {RunId} was not updated ({Code}).", _runId, refusal.Code);
            return false;
        }
    }

    // Each finishing step returns whether the reader was shown answer text.
    private async Task<bool> FinishLongRunAsync(CancellationToken cancellationToken) => await PostAnswerAsync(await FinalAsync(cancellationToken), cancellationToken);

    // The run ended after its delivery finished: it was answered when an answer message was posted and the run stored an answer that is
    // not only whitespace. A stream the user stopped posted none.
    private async Task<bool> FinishedAsync(CancellationToken cancellationToken)
    {
        if (_teams.AnswerMessages == 0) return false;
        try { return !string.IsNullOrWhiteSpace((await FinalAsync(cancellationToken)).Answer); }
        catch (RelayRunUnreadable) { return false; }
    }

    // The answer, or the run's outcome when it wrote none, in messages within the size limit, the outcome after an answer that did not complete.
    // The first ends an open stream; each message commits before the next one is sent, so a takeover continues where the answer stopped. A
    // message and its commit are not cancelled.
    private async Task<bool> PostAnswerAsync(FinalAnswer final, CancellationToken cancellationToken)
    {
        var limit = options.MessageBytes - TeamsAnswer.Size(Header());
        List<TeamsAnswerMessage> messages = [.. TeamsAnswer.Messages(final.Answer, final.Evidence, _origin, _delivery.ConversationId, limit, _ => TooLong())];

        var (outcome, answered) = Outcome(_watch.Run.Outcome, messages.Count > 0);
        if (outcome is not null)
        {
            if (answered && TeamsAnswer.Size(messages[^1].Text + "\n\n" + outcome) <= limit) messages[^1] = messages[^1] with { Text = messages[^1].Text + "\n\n" + outcome };
            else messages.Add(new() { Text = outcome });
        }

        messages[0] = messages[0] with { Text = Header() + messages[0].Text };

        // Each message commits before the next; the first finishes a known stream.
        for (var i = _teams.AnswerMessages; i < messages.Count; i++)
        {
            var message = messages[i];
            if (i == 0 && _teams is { State: TeamsDeliveryState.Streaming, StreamId: { } stream })
            {
                try
                {
                    await WithEntitiesAsync(entities => SendAsync(access => teams.FinishStreamAsync(access.Token, ServiceUrl, Conversation, stream,
                        Reply(TeamsAnswer.Activity(message.Text, Format, message.Sources, entities)), SendSteps.Uncancelled), cancellationToken));
                }
                catch (TeamsRefusal refusal) when (StoppedByUser(refusal))
                {
                    logger.LogInformation("The stream of run {RunId} was stopped in Teams as the answer was ending.", _runId);
                    await CommitAsync(x => x.State = TeamsDeliveryState.Finished, cancellationToken, whenWithdrawn: true);
                    return false;
                }
                catch (TeamsRefusal refusal) when (Declined(refusal))
                {
                    // Teams shows the stream as it was; the answer follows it as messages.
                    logger.LogInformation("Teams refused the final message of run {RunId}'s stream ({Code}: {Reason}); the answer follows as messages.",
                        _runId, refusal.Code, refusal.Reason);
                    await PostAsync(message, cancellationToken);
                }
            }
            else await PostAsync(message, cancellationToken);
            var posted = i + 1;
            await CommitAsync(x => x.AnswerMessages = posted, SendSteps.Uncancelled, whenWithdrawn: posted == messages.Count);
        }

        if (_teams is { State: TeamsDeliveryState.LongRun, ProgressMessageId: { } progress })
            await RemoveProgressAsync(progress, RelayOutcome.Completed(_watch.Run.Outcome) ? Done : Ended, cancellationToken);
        await CommitAsync(x => x.State = TeamsDeliveryState.Finished, cancellationToken, whenWithdrawn: true);
        return answered;
    }

    // The progress message goes once the answer is posted; one Teams does not delete shows the end instead.
    private async Task RemoveProgressAsync(string progress, string end, CancellationToken cancellationToken)
    {
        try { await SendAsync(access => teams.DeleteAsync(access.Token, ServiceUrl, Conversation, progress, cancellationToken), cancellationToken); }
        catch (TeamsRefusal refusal) when (Declined(refusal))
        {
            logger.LogInformation("Teams did not delete the progress message of run {RunId} ({Code}); it shows the end.", _runId, refusal.Code);
            await QuietlyAsync(access => teams.UpdateAsync(access.Token, ServiceUrl, Conversation, progress, Message(end), false, cancellationToken),
                "end the progress message", cancellationToken);
        }
    }

    private Task PostAsync(TeamsAnswerMessage message, CancellationToken cancellationToken) =>
        WithEntitiesAsync(entities => SendAsync(access => PostAsync(access, Reply(TeamsAnswer.Activity(message.Text, Format, message.Sources, entities)),
            SendSteps.Uncancelled), cancellationToken));

    // A new message of the delivery: in the conversation, or for a personal chat thread in that thread. Edits name the message alone.
    private Task<string?> PostAsync(TeamsAppAccess access, MessageActivityInput activity, CancellationToken cancellationToken) =>
        teams.SendAsync(access.Token, ServiceUrl, Conversation, activity, false, cancellationToken, ThreadRoot);

    // A message Teams rejects with its citations and label is sent again without them.
    private async Task WithEntitiesAsync(Func<bool, Task> send)
    {
        try { await send(true); }
        catch (TeamsRefusal refusal) when (Declined(refusal) && refusal.Code != "ContentStreamNotAllowed")
        {
            logger.LogInformation("Teams rejected a message of run {RunId} with its entities ({Code}: {Reason}); it is sent without them.", _runId, refusal.Code,
                refusal.Reason);
            await send(false);
        }
    }

    // What the conversation is told about the run's outcome, after its answer text or in place of it.
    private static (string? Text, bool Answered) Outcome(AiRunOutcome? outcome, bool answered) => (RelayOutcome.Ending(outcome) switch
    {
        IntegrationRunEnding.Completed => answered ? null : "I finished without an answer to show.",
        IntegrationRunEnding.Stopped => answered ? "_Stopped before the answer was complete._" : "Stopped before I could answer.",
        IntegrationRunEnding.LimitReached =>
            answered ? "_I stopped because a limit was reached._" : "I stopped because a limit was reached before I could answer.",
        _ => answered ? "_Something went wrong before the answer was complete._" : "Something went wrong and I couldn't answer. Try asking again."
    }, answered);

    // The note in place of a block too long for a message.
    private string TooLong() => $"_This part is too long for a Teams message. [Open the whole answer in Corfedo]({Thread()})._";

    private string Thread() => new Uri(_origin, "threads/" + _delivery.ConversationId.ToString("D")).AbsoluteUri;

    private sealed record FinalAnswer
    {
        public required string Answer { get; init; }
        public required IReadOnlyCollection<AiConversationEvidence> Evidence { get; init; }
    }

    // The run's stored answer and its evidence, from its conversation as the requester reads it through the installation (RelayFinalAnswer).
    private async Task<FinalAnswer> FinalAsync(CancellationToken cancellationToken)
    {
        var run = await RelayFinalAnswer.ReadAsync(runs, Actor(), _delivery.ConversationId, _runId, logger, cancellationToken);
        return new() { Answer = run.Answer ?? "", Evidence = run.Evidence };
    }

    // A delivery that fails: a known stream ends with what it showed, a progress message is deleted or shows that the run ended, and the
    // conversation is told that the answer could not be delivered, as far as Teams accepts it. The conversation is told at most once per run,
    // by the stream's end or by a message: a takeover of the failed delivery finds the claim and tells it nothing more.
    private async Task NotifyUndeliveredAsync(CancellationToken cancellationToken)
    {
        switch (_teams)
        {
            case { State: TeamsDeliveryState.Streaming, StreamId: { } stream }:
                if (await QuietlyAsync(access => TellUndeliveredAsync(send => teams.FinishStreamAsync(access.Token, ServiceUrl, Conversation, stream,
                        Message(Undelivered), send)), "end the stream of an undelivered answer", cancellationToken))
                    return;
                break;
            case { State: TeamsDeliveryState.LongRun, ProgressMessageId: { } progress }:
                if (!await QuietlyAsync(access => teams.DeleteAsync(access.Token, ServiceUrl, Conversation, progress, cancellationToken),
                    "delete the progress message of an undelivered answer", cancellationToken))
                    await QuietlyAsync(access => teams.UpdateAsync(access.Token, ServiceUrl, Conversation, progress, Message(Ended), false, cancellationToken),
                        "close the progress message of an undelivered answer", cancellationToken);
                break;
        }
        await QuietlyAsync(access => TellUndeliveredAsync(send => PostAsync(access, Message(Undelivered), send)),
            "post that the answer could not be delivered", cancellationToken);
    }

    private Task TellUndeliveredAsync(Func<CancellationToken, Task> send) =>
        TeamsSends.AtMostOnceAsync(destination, logger, _delivery.TenantId, _runId, SendSteps.Undelivered, send);

    // A withdrawn delivery: an answer in progress closes with the note, as far as Teams accepts it; nothing is sent where the agent was removed.
    private async Task CloseWithdrawnAsync(CancellationToken cancellationToken)
    {
        if (_removed) return;
        switch (_teams)
        {
            case { State: TeamsDeliveryState.Streaming, StreamId: { } stream }:
                await QuietlyAsync(access => teams.FinishStreamAsync(access.Token, ServiceUrl, Conversation, stream, Message(DeletedNote), cancellationToken),
                    "end the stream of a withdrawn answer", cancellationToken);
                break;
            case { State: TeamsDeliveryState.LongRun, ProgressMessageId: { } progress }:
                await QuietlyAsync(access => teams.UpdateAsync(access.Token, ServiceUrl, Conversation, progress, Message(DeletedNote),
                    false, cancellationToken), "close the progress message of a withdrawn answer", cancellationToken);
                break;
        }
    }

    // Records the agent removed from the delivery's group chat or team, which withdraws the deliveries there; a personal chat has no record.
    private async Task RecordRemovedAsync(CancellationToken cancellationToken)
    {
        _removed = true;
        (string Id, TeamsMembershipKind Kind)? membership = _teams.Kind switch
        {
            TeamsConversationKind.GroupChat => (Conversation, TeamsMembershipKind.GroupChat),
            TeamsConversationKind.Channel when _teams.TeamId is { } team => (team, TeamsMembershipKind.Team),
            _ => null
        };
        if (membership is { } removed)
            await destination.InvokeSystemAsync(new RecordTeamsConversation
            {
                TenantId = _delivery.TenantId, InstallationId = _delivery.InstallationId, ConversationId = removed.Id, Kind = removed.Kind,
                ServiceUrl = _teams.ServiceUrl, Removed = true
            }, cancellationToken);
    }

    // Asks AI API to cancel the run as its requester; a refusal leaves the run to end by itself.
    private async Task CancelRunAsync(CancellationToken cancellationToken)
    {
        lock (_watch.Run) if (_watch.Run.Ended) return;
        try { await runs.CancelAsync(Actor(), _runId, cancellationToken); }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(error, "Run {RunId}, whose answer is not delivered, was not cancelled.", _runId);
        }
    }

    // A call whose failure changes nothing more; whether Teams accepted it.
    private async Task<bool> QuietlyAsync(Func<TeamsAppAccess, Task> call, string what, CancellationToken cancellationToken)
    {
        try
        {
            await CallAsync(async access => { await call(access); return true; }, cancellationToken);
            return true;
        }
        catch (Exception error) when (error is TeamsRefusal or TeamsEntraFailure or TeamsAppUnavailable or RelayInstallationInactive or HttpRequestException
            || error is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Teams did not {What} for run {RunId} ({Code}).", what, _runId, Code(error));
            return false;
        }
    }

    // A call that must succeed: throttling and other transient failures are retried after Retry-After or a growing pause. A response lost
    // in transit is retried as well, so a message may be posted twice rather than not at all: every call it makes is an at-least-once create
    // (the progress message, an answer message) or repeats freely (an edit, a deletion, the end of a known stream).
    private async Task<T> SendAsync<T>(Func<TeamsAppAccess, Task<T>> call, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await CallAsync(call, cancellationToken); }
            catch (Exception error) when (attempt < Attempts && error is TeamsRefusal or HttpRequestException or TaskCanceledException && Transient(error)
                && !cancellationToken.IsCancellationRequested)
            {
                var retry = (error as TeamsRefusal)?.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
                _nextCall = Max(_nextCall, time.GetUtcNow() + retry);
            }
        }
    }

    private async Task SendAsync(Func<TeamsAppAccess, Task> call, CancellationToken cancellationToken) =>
        await SendAsync(async access => { await call(access); return true; }, cancellationToken);

    // One request, at least the interval after the previous one in the conversation and after any Retry-After, with the app's token as it is
    // now. A refused token is dropped, so the next request asks Entra for a new one.
    private async Task<T> CallAsync<T>(Func<TeamsAppAccess, Task<T>> call, CancellationToken cancellationToken)
    {
        var access = await AccessAsync(cancellationToken);
        if (_nextCall > time.GetUtcNow()) await Task.Delay(_nextCall - time.GetUtcNow(), time, cancellationToken);
        try { return await call(access); }
        catch (TeamsRefusal refusal)
        {
            if (refusal.Unauthorized) tokens.Refused(_appId);
            if (refusal.RetryAfter is { } retry) _nextCall = Max(_nextCall, time.GetUtcNow() + retry);
            throw;
        }
        finally { _nextCall = Max(_nextCall, time.GetUtcNow() + options.Interval); }
    }

    // The app's access while the installation is eligible; an installation that is not ends the delivery.
    private async Task<TeamsAppAccess> AccessAsync(CancellationToken cancellationToken)
    {
        if (await credentials.EligibleAsync(_delivery.TenantId, _delivery.InstallationId, cancellationToken) is not { } credential) throw new RelayInstallationInactive();
        _appId = credential.AppId;
        return await tokens.ForAsync(credential.AppId, cancellationToken) ?? throw new TeamsAppUnavailable();
    }

    // Microsoft 365 Copilot shows no message or stream update sent as extendedmarkdown, though Teams accepts it, and renders the same Markdown
    // from markdown.
    private TextFormat Format => _teams.Kind == TeamsConversationKind.Copilot ? TextFormats.Markdown : TextFormats.ExtendedMarkdown;

    private MessageActivityInput Message(string text) => Reply(new MessageActivityInput().WithText(text, Format));

    // Every activity of the answer replies to the message that asked.
    private MessageActivityInput Reply(MessageActivityInput activity)
    {
        activity.ReplyToId = _teams.RequestActivityId;
        return activity;
    }

    // The informative update: the current tool call or subagent, otherwise the latest paragraph of the interim text on one line, shortened at
    // a word.
    private static string Informative(IReadOnlyList<RelayTool> tools, string text)
    {
        if (tools.LastOrDefault(x => x.State == RelayToolState.InProgress) is { } current) return current.Title + "…";
        // The lines after the last blank line, which may hold spaces or end with \r.
        var lines = text.TrimEnd().Split('\n');
        var paragraph = string.Join(' ', lines[(Array.FindLastIndex(lines, string.IsNullOrWhiteSpace) + 1)..].Select(x => x.Trim()));
        if (paragraph.Length == 0) return Working;
        if (paragraph.Length <= InformativeCharacters) return paragraph;
        var cut = paragraph.LastIndexOf(' ', InformativeCharacters - 1);
        return paragraph[..(cut > 0 ? cut : InformativeCharacters - 1)].TrimEnd() + "…";
    }

    // The progress message's line: the informative update, in a long run under the note that the run is still working.
    private string ProgressLine(IReadOnlyList<RelayTool> tools, string text)
    {
        var informative = Informative(tools, text);
        return ThreadRoot is not null ? informative : informative == Working ? ProgressText : ProgressText + "\n\n" + informative;
    }

    // In group chats and channels the answer names whose access answers.
    private string Header() => InChannel ? $"_Requested by {Name()}, answered with their access._\n\n" : "";

    // The requester's name as text, so Markdown characters in it do not format the header.
    private string Name() => _teams.RecipientName.Length > 0 ? MarkdownCharacter().Replace(_teams.RecipientName, @"\$0") : "a member of this conversation";

    [GeneratedRegex(@"[\\`*_\[\]<>~#|]")]
    private static partial Regex MarkdownCharacter();

    private static bool StoppedByUser(TeamsRefusal refusal) =>
        refusal is { Code: "ContentStreamNotAllowed" } && refusal.Reason.Contains("cancelled by user", StringComparison.OrdinalIgnoreCase);

    // A refusal the relay works around: a client error other than throttling, a refused token, a removal, a block or a stopped stream.
    private static bool Declined(TeamsRefusal refusal) =>
        (int)refusal.Status is >= 400 and < 500 && refusal.Status != HttpStatusCode.TooManyRequests && !refusal.Unauthorized && !refusal.Removed && !refusal.Blocked
        && !StoppedByUser(refusal);

    // Throttling, Teams or Entra unavailable, a refused token or a connection that failed may succeed when repeated; Entra's refusal of the
    // app's credential does not.
    private static bool Transient(Exception error) => error switch
    {
        TeamsRefusal refusal => refusal.Status == HttpStatusCode.TooManyRequests || (int)refusal.Status >= 500 || refusal.Unauthorized,
        TeamsEntraFailure entra => entra.Transient,
        _ => true
    };

    // A recorded error code: Teams' or Entra's, within the column's length.
    private static string Code(Exception error)
    {
        var code = error switch
        {
            TeamsRefusal { Code: { Length: > 0 } teamsCode } => teamsCode,
            TeamsRefusal refusal => "http_" + (int)refusal.Status,
            TeamsEntraFailure { Code: { Length: > 0 } entraCode } => entraCode,
            TeamsAppUnavailable => TeamsAppUnavailable.ErrorCode,
            _ => IntegrationErrorCodes.Unexpected
        };
        return code.Length <= 64 ? code : code[..64];
    }

    private IntegrationActor Actor() => TeamsInbound.Actor(_delivery.TenantId, _delivery.InstallationId, _delivery.ActorId);

    // Commits a change of the Teams delivery, with the cursor and the stream's sequence, while the lease is held and, unless whenWithdrawn, its
    // conversation was not deleted; the in-memory copy follows. A commit when withdrawn records what Teams already shows, and the delivery
    // closes at its next step.
    private async Task CommitAsync(Action<TeamsDelivery> change, CancellationToken cancellationToken, bool whenWithdrawn = false)
    {
        var next = new TeamsDelivery();
        TeamsDeliveryProgress.Of(_teams).ApplyTo(next);
        change(next);
        var hold = await destination.InvokeSystemAsync(new CommitTeamsDelivery
        {
            TenantId = _delivery.TenantId, Lease = lease, Cursor = _watch.Cursor, StreamSequence = _sequence, Progress = TeamsDeliveryProgress.Of(next),
            WhenWithdrawn = whenWithdrawn
        }, cancellationToken);
        if (hold == DeliveryHold.Lost) throw new DeliveryLeaseLost($"The delivery of run {_runId} is no longer held by this relay.");
        if (hold == DeliveryHold.Withdrawn && !whenWithdrawn) throw new RelayConversationDeleted();
        change(_teams);
        if (hold == DeliveryHold.Withdrawn) Withdraw();
    }

    // Commits the cursor and the stream's sequence; whether the lease still holds the delivery and whether it was withdrawn.
    private async Task<DeliveryHold> HoldAsync(CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new CommitTeamsDelivery
        {
            TenantId = _delivery.TenantId, Lease = lease, Cursor = _watch.Cursor, StreamSequence = _sequence, WhenWithdrawn = true
        }, cancellationToken);

    // Every progress interval while the answer is delivered, commits a cursor or sequence that moved on; a withdrawal it sees closes the delivery.
    private async Task RecordProgressAsync(CancellationToken cancellationToken)
    {
        var recorded = (_watch.Cursor, _sequence);
        try
        {
            while (true)
            {
                await Task.Delay(relay.Progress, time, cancellationToken);
                var current = (_watch.Cursor, _sequence);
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

    private static TimeSpan Max(TimeSpan first, TimeSpan second) => first > second ? first : second;

    private static DateTimeOffset Max(DateTimeOffset first, DateTimeOffset second) => first > second ? first : second;
}

/// <summary>The Teams app has no credential in this process, so the relay has no token to send with.</summary>
public sealed class TeamsAppUnavailable : Exception
{
    public const string ErrorCode = "app_credential_missing";
}
