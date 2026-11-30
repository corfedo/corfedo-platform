using System.Runtime.CompilerServices;
using Corfedo.Contracts.Execution;

namespace Corfedo.Contracts.Ai;

/// <summary>
/// Follows a run watch across reopens of its remote stream; channels use it as the dispatch of <see cref="ChannelStream.RunAsync{T}"/>, so every
/// reopened stream keeps the admitted authority, the channel's credential revalidation and the caller's cancellation.
/// <para>
/// Its position is the last fully delivered state: the sequence of the last event passed on, the sequence the last snapshot passed on reflects,
/// or the first open's cursor. Heartbeats never move it. A reset, the snapshot that follows it, the snapshot's text frames and its end frame are
/// held until the end frame arrives and then passed on together, so a stream interrupted inside them is reopened from the position before them
/// and the reader never sees a partial snapshot, duplicated text or skipped state.
/// </para>
/// <para>
/// Only <see cref="FailureCode.Unavailable"/> reopens. After the receiver's token-expiry end or a retired channel generation
/// (<see cref="RemoteStreamEnds"/>) the stream reopens at once; after other unavailability it waits <see cref="FirstDelay"/>, doubling up to
/// <see cref="MaximumDelay"/>, each wait with ±20 % jitter. The delay resets when a frame is passed on. After <see cref="MaximumAttempts"/>
/// consecutive opens that pass on no frame, the stream ends with the last failure. Every wait ends with the stream's cancellation.
/// </para>
/// </summary>
public static class AgentRunWatchResumption
{
    public const int MaximumAttempts = 5;
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(250), MaximumDelay = TimeSpan.FromSeconds(5);

    public static async IAsyncEnumerable<WatchAgentRunItem> FollowAsync(IGateway gateway, WatchAgentRunRequest request, InvocationAuthority authority,
        TimeProvider time, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var position = request.AfterSequence;
        var delay = FirstDelay;
        var attempts = 0;
        while (true)
        {
            var held = new List<WatchAgentRunItem>();
            var delivered = false;
            OperationFailure? failure = null;
            await using (var frames = gateway.StreamAsync(request with { AfterSequence = position }, authority, cancellationToken).GetAsyncEnumerator(cancellationToken))
            {
                while (true)
                {
                    try
                    {
                        if (!await frames.MoveNextAsync()) yield break;
                    }
                    catch (OperationFailure unavailable) when (unavailable.Code == FailureCode.Unavailable)
                    {
                        failure = unavailable;
                        break;
                    }

                    var frame = frames.Current;
                    switch (frame.Kind)
                    {
                        case WatchAgentRunItemKind.Reset or WatchAgentRunItemKind.Snapshot or WatchAgentRunItemKind.SnapshotText:
                            held.Add(frame);
                            continue;
                        case WatchAgentRunItemKind.SnapshotEnd:
                            held.Add(frame);
                            foreach (var part in held) yield return part;
                            held.Clear();
                            position = frame.ThroughSequence;
                            break;
                        case WatchAgentRunItemKind.Event:
                            yield return frame;
                            position = frame.Event!.Sequence;
                            break;
                        default:
                            yield return frame;
                            break;
                    }

                    (delivered, delay, attempts) = (true, FirstDelay, 0);
                }
            }

            if (!delivered && ++attempts >= MaximumAttempts) throw failure!;
            if (RemoteStreamEnds.ReopensAtOnce(failure!)) continue;
            var jittered = delay * (0.8 + 0.4 * Random.Shared.NextDouble());
            await Task.Delay(jittered, time, cancellationToken);
            delay = delay * 2 < MaximumDelay ? delay * 2 : MaximumDelay;
        }
    }
}
